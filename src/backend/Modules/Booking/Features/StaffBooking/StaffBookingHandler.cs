using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DentalClinic.Modules.Booking.Availability;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Features.AdminAppointments;
using DentalClinic.Modules.Booking.Features.CreateAppointment;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.Notifications.Contracts;
using DentalClinic.Modules.Patients.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DentalClinic.Modules.Booking.Features.StaffBooking;

/// <summary>
/// Committed staff booking (admin only; also the idempotent replay body). Patient name and phone are the STORED values
/// read from Patients: for a reused patient that is the existing name, never the typed one.
/// </summary>
/// <param name="PatientRegistration"><c>created</c> (new patient from the typed name) or <c>reused</c> (existing patient
/// with this phone; its stored name was kept).</param>
/// <param name="EnteredNameMatches">False when the typed name differs from the stored name of a reused patient: the
/// typed name was NOT saved.</param>
/// <param name="CalendarDate">Clinic-local date in the configured zone (the admin calendar's day).</param>
public sealed record StaffBookingReceipt(
    string Reference,
    string Status,
    int Version,
    AdminNamedRef Doctor,
    AdminNamedRef Service,
    AdminPatientRef Patient,
    string PatientRegistration,
    bool EnteredNameMatches,
    DateTime StartAtUtc,
    DateTime OccupiedUntilUtc,
    DateTimeOffset StartLocal,
    DateTimeOffset AppointmentEndLocal,
    int DurationMinutes,
    string TimeZone,
    DateOnly CalendarDate,
    string Source,
    Guid CreatedByStaffId,
    DateTime CreatedAtUtc,
    string BookingMode,
    bool OnlineSelfService);

/// <summary>
/// The ONE rule for immediate staff bookings (MVP-014, DEC-026), used by the preview and by the command: the persisted
/// policy with only the minimum lead time set to 0 (grid, hours, closures, buffer fit, DST and horizon unchanged), then
/// only starts strictly after the server's now. A start equal to now, or in the past, never qualifies.
/// </summary>
internal static class ImmediateBookingRule
{
    public static IReadOnlyList<AvailableSlot> Calculate(
        DoctorDaySchedule schedule, AvailabilityPolicy policy, IReadOnlyCollection<OccupiedInterval> occupied, DateTimeOffset now) =>
        [.. AvailabilityCalculator.Calculate(schedule, policy with { MinimumLeadTimeMinutes = 0 }, occupied, now)
            .Where(s => s.StartAtUtc > now.UtcDateTime)];
}

/// <param name="PhoneE164">Normalized E.164.</param>
/// <param name="FullName">Trimmed.</param>
/// <param name="ImmediateReason">MVP-014: non-null exactly for an immediate booking (trimmed, validated).</param>
internal sealed record StaffBookingCommand(
    Guid StaffAccountId, string IdempotencyKey, Guid DoctorId, Guid ServiceId, DateTime StartAtUtc, string PhoneE164, string FullName,
    string? ImmediateReason = null)
{
    public bool IsImmediate => ImmediateReason is not null;

    /// <summary>EDHR-002A: the staff session, revalidated inside the booking transaction (with the account).</summary>
    public Guid SessionId { get; init; }

    /// <summary>EDHR-002A: audit route template of the calling endpoint.</summary>
    public string? Route { get; init; }

    // ---- EDHR-002B patient selection; all default for the pre-EDHR request shape ----

    public Guid? SelectedPatientId { get; init; }

    public bool CreateNewPatient { get; init; }

    public bool AcknowledgeDuplicate { get; init; }

    public bool AllowPhoneSelfService { get; init; }

    /// <summary>Trimmed; non-null exactly when <see cref="AllowPhoneSelfService"/>.</summary>
    public string? GrantReason { get; init; }

    public bool HasPatientSelection => SelectedPatientId is not null || CreateNewPatient || AcknowledgeDuplicate || AllowPhoneSelfService;

    /// <summary>Never print PII or the reason.</summary>
    public override string ToString() => $"StaffBookingCommand {{ StaffAccountId = {StaffAccountId}, DoctorId = {DoctorId}, Immediate = {IsImmediate} }}";
}

internal abstract record StaffBookingOutcome
{
    public sealed record Booked(Guid AppointmentId, bool Replayed) : StaffBookingOutcome;

    public sealed record Failed(BookingFailure Failure) : StaffBookingOutcome;

    /// <summary>No availability policy / clinic time zone: fail closed (no speculative slot).</summary>
    public sealed record NotConfigured : StaffBookingOutcome;

    /// <summary>EDHR-002A: the session/account no longer grants the needed permission (revalidated in the transaction).</summary>
    public sealed record Forbidden(string Permission = StaffPermissions.AppointmentsManage) : StaffBookingOutcome;

    /// <summary>EDHR-002B: Patients refused the record choice; nothing was written.</summary>
    public sealed record PatientRefused(StaffPatientOutcome Reason) : StaffBookingOutcome;
}

/// <summary>Test seams inside each commit attempt. Production registers <see cref="NoOpStaffBookingObserver"/>.</summary>
internal interface IStaffBookingObserver
{
    /// <summary>The policy, staff-key and doctor schedule locks are held; the policy has not been read and nothing written yet.</summary>
    Task AfterLocksAsync(int attempt, CancellationToken cancellationToken);

    /// <summary>The slot was validated and the patient registered (same transaction); the calendar entry is not inserted yet.</summary>
    Task BeforeWriteAsync(int attempt, CancellationToken cancellationToken);

    /// <summary>Every write was flushed; COMMIT has not run.</summary>
    Task BeforeCommitAsync(int attempt, CancellationToken cancellationToken);
}

internal sealed class NoOpStaffBookingObserver : IStaffBookingObserver
{
    public Task AfterLocksAsync(int attempt, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task BeforeWriteAsync(int attempt, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task BeforeCommitAsync(int attempt, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Staff-created booking (MVP-010, proposed DEC-023). Authorized by the staff session; NO OTP proof is required, used
/// or invented. Each attempt is ONE PostgreSQL transaction on Booking's connection that, in this fixed order:
/// <list type="number">
/// <item>takes the global policy lock in SHARED mode (<see cref="BookingPolicyLock"/>, MVP-012) as its first lock;</item>
/// <item>locks (staff account, Idempotency-Key) with an advisory lock and answers an existing record as a replay
///   (identical fingerprint) or a conflict;</item>
/// <item>takes the doctor's schedule lock in SHARED mode (<see cref="ClinicScheduleLock"/>), exactly like public
///   booking: Clinic schedule writers (exclusive) wait, so the schedule read next cannot change before commit;</item>
/// <item>revalidates with a FRESH clock and the persisted policy (read after the policy lock): eligibility, working hours, closures, grid, lead time,
///   horizon, duration + buffer and DST (the same <see cref="AvailabilityCalculator"/> as public availability);</item>
/// <item>registers or reuses the patient through Patients' <see cref="IStaffPatientRegistry"/> IN THIS SAME
///   TRANSACTION (the patient row lock comes after the schedule lock, never before);</item>
/// <item>inserts calendar entry → appointment (source staff, real staff id, no proof) + append-only staff booking
///   record + confirmation outbox message, then commits.</item>
/// </list>
/// The exclusion constraint is the final overlap arbiter against appointments, manual blocks and concurrent inserts
/// (23P01 → 409). Any failure rolls back EVERYTHING, including a newly created patient. 40P01 retries the whole attempt
/// with bounded backoff; afterwards 409 only if an overlapping active entry exists, else 503.
/// </summary>
internal sealed partial class StaffBookingHandler(
    IServiceScopeFactory scopes,
    IStaffBookingObserver observer,
    TimeProvider clock,
    ILogger<StaffBookingHandler> logger)
{
    internal const int MaxAttempts = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<StaffBookingOutcome> HandleAsync(StaffBookingCommand command, CancellationToken cancellationToken)
    {
        var fingerprint = Fingerprint(command);
        AvailableSlot? lastSlot = null;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var (outcome, slot) = await CommitAsync(command, fingerprint, attempt, cancellationToken);
                lastSlot = slot ?? lastSlot;
                return outcome;
            }
            catch (Exception ex) when (CreateAppointmentHandler.FindPostgres(ex) is { SqlState: PostgresErrorCodes.ExclusionViolation, ConstraintName: "ex_calendar_entries_doctor_no_overlap" })
            {
                return new StaffBookingOutcome.Failed(BookingFailure.SlotUnavailable);
            }
            catch (Exception ex) when (CreateAppointmentHandler.FindPostgres(ex) is { SqlState: PostgresErrorCodes.UniqueViolation } unique
                                       && unique.ConstraintName is "ix_appointments_reference" or "ix_staff_bookings_staff_account_id_idempotency_key"
                                       && attempt < MaxAttempts)
            {
                // A reference collision (new random reference next time) or a twin that committed the same key first
                // (defensive: the advisory lock prevents it; the next attempt answers it as a replay).
            }
            catch (Exception ex) when (CreateAppointmentHandler.FindPostgres(ex) is { SqlState: PostgresErrorCodes.DeadlockDetected })
            {
                LogDeadlock(logger, attempt);
                if (attempt >= MaxAttempts)
                {
                    return lastSlot is { } s && await IsOccupiedAsync(command.DoctorId, s.StartAtUtc, s.EndAtUtc, cancellationToken)
                        ? new StaffBookingOutcome.Failed(BookingFailure.SlotUnavailable)
                        : new StaffBookingOutcome.Failed(BookingFailure.TemporarilyUnavailable);
                }

                await Task.Delay(CreateAppointmentHandler.Backoff(attempt), cancellationToken);
            }
        }
    }

    private async Task<(StaffBookingOutcome Outcome, AvailableSlot? Slot)> CommitAsync(
        StaffBookingCommand command, byte[] fingerprint, int attempt, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<BookingDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // 0. Policy protocol (DEC-024): shared, FIRST lock of the transaction, held until commit.
        await BookingPolicyLock.AcquireSharedAsync(db.Database, cancellationToken);

        // 1. Same staff + key serialized until commit; a committed twin is answered as a replay or a conflict.
        await db.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({"staff-booking:" + command.StaffAccountId.ToString("N") + ":" + command.IdempotencyKey}, 0))",
            cancellationToken);

        // 1b. EDHR-002A: current access, revalidated in THIS transaction (account row share-locked until commit, so a
        //     concurrent role revocation/disable cannot commit in between). Replays are authorized too.
        var access = await services.GetRequiredService<IStaffAccessGuard>()
            .RevalidateAsync(command.StaffAccountId, command.SessionId, transaction.GetDbTransaction(), cancellationToken);
        if (access?.Has(StaffPermissions.AppointmentsManage) != true)
        {
            return (new StaffBookingOutcome.Forbidden(), null);
        }

        // EDHR-002B: choosing a record needs patients.read; granting a phone needs patients.channel.manage.
        if (command.SelectedPatientId is not null && !access.Has(StaffPermissions.PatientsRead))
        {
            return (new StaffBookingOutcome.Forbidden(StaffPermissions.PatientsRead), null);
        }

        if (command.AllowPhoneSelfService && !access.Has(StaffPermissions.PatientsChannelManage))
        {
            return (new StaffBookingOutcome.Forbidden(StaffPermissions.PatientsChannelManage), null);
        }

        var existing = await db.StaffBookings.AsNoTracking()
            .SingleOrDefaultAsync(r => r.StaffAccountId == command.StaffAccountId && r.IdempotencyKey == command.IdempotencyKey, cancellationToken);
        if (existing is not null)
        {
            if (!CryptographicOperations.FixedTimeEquals(existing.RequestFingerprint, fingerprint))
            {
                return (new StaffBookingOutcome.Failed(BookingFailure.IdempotencyKeyConflict), null);
            }

            await services.GetRequiredService<IAccessAudit>().RecordAsync(
                new AccessAuditEntry(command.StaffAccountId, command.SessionId, StaffPermissions.AppointmentsManage, AccessAuditActions.Create,
                    AccessAuditResources.Appointment, existing.AppointmentId, AccessAuditOutcomes.Allowed, command.Route, "replay"),
                transaction.GetDbTransaction(), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return (new StaffBookingOutcome.Booked(existing.AppointmentId, Replayed: true), null);
        }

        // 2. Schedule synchronization contract (same as public booking): shared; Clinic writers take it exclusively.
        await db.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock_shared(hashtextextended({ClinicScheduleLock.KeyFor(command.DoctorId)}, 0))", cancellationToken);
        await observer.AfterLocksAsync(attempt, cancellationToken);

        // 3. Fresh clock and policy for THIS attempt (read under the policy lock); fail closed without a valid policy row.
        if ((await services.GetRequiredService<BookingPolicyStore>().GetPolicyAsync(cancellationToken)).Policy is not { } policy)
        {
            return (new StaffBookingOutcome.NotConfigured(), null);
        }

        var nowOffset = clock.GetUtcNow();
        var now = nowOffset.UtcDateTime;
        var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(command.StartAtUtc, policy.TimeZone));
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowOffset, policy.TimeZone).DateTime);
        if (localDate < today)
        {
            return (Fail(BookingFailure.DateInPast), null);
        }

        if (command.IsImmediate && localDate != today)
        {
            return (Fail(BookingFailure.ImmediateBookingNotSameDay), null); // later days use a normal booking
        }

        if (localDate > today.AddDays(policy.MaximumDaysAhead))
        {
            return (Fail(BookingFailure.DateBeyondWindow), null);
        }

        var lookup = await services.GetRequiredService<IClinicScheduleReader>()
            .GetDayScheduleAsync(command.DoctorId, command.ServiceId, localDate, cancellationToken);
        switch (lookup.Status)
        {
            case ScheduleLookupStatus.DoctorNotFound: return (Fail(BookingFailure.DoctorNotFound), null);
            case ScheduleLookupStatus.ServiceNotFound: return (Fail(BookingFailure.ServiceNotFound), null);
            case ScheduleLookupStatus.ServiceNotOfferedByDoctor: return (Fail(BookingFailure.ServiceNotOffered), null);
        }

        var schedule = lookup.Schedule!;
        // Immediate mode (DEC-026) bypasses ONLY the minimum lead time, with the fresh clock: start > now.
        var candidates = command.IsImmediate
            ? ImmediateBookingRule.Calculate(schedule, policy, [], nowOffset)
            : AvailabilityCalculator.Calculate(schedule, policy, [], nowOffset);
        var slot = candidates.FirstOrDefault(s => s.StartAtUtc == command.StartAtUtc);
        if (slot is null)
        {
            return (Fail(BookingFailure.SlotNotBookable), null); // hours, closure, break, grid, buffer, lead time (normal), past/now, horizon, DST
        }

        // 4. Patient: created or reused by Patients, inside THIS transaction (rolled back with any later failure).
        var patient = await services.GetRequiredService<IStaffPatientRegistry>().RegisterAsync(
            new StaffPatientRegistrationRequest(command.PhoneE164, command.FullName, command.StaffAccountId)
            {
                SelectedPatientId = command.SelectedPatientId,
                CreateNewPatient = command.CreateNewPatient,
                AcknowledgeDuplicate = command.AcknowledgeDuplicate,
                AllowPhoneSelfService = command.AllowPhoneSelfService,
                GrantReason = command.GrantReason,
            },
            transaction.GetDbTransaction(), cancellationToken);
        if (!patient.Succeeded)
        {
            return (new StaffBookingOutcome.PatientRefused(patient.Outcome), null);
        }

        if (patient.GrantAdded && command.AllowPhoneSelfService)
        {
            // The explicit grant is audited atomically with it (ids and codes only).
            await services.GetRequiredService<IAccessAudit>().RecordAsync(
                new AccessAuditEntry(command.StaffAccountId, command.SessionId, StaffPermissions.PatientsChannelManage, AccessAuditActions.Create,
                    AccessAuditResources.PatientChannel, patient.PatientId, AccessAuditOutcomes.Allowed, command.Route, "channel_grant"),
                transaction.GetDbTransaction(), cancellationToken);
        }

        await observer.BeforeWriteAsync(attempt, cancellationToken);

        // 5. Writes. The exclusion constraint decides overlaps with every other active entry (23P01).
        var entry = new CalendarEntry(command.DoctorId, CalendarEntryKind.Appointment, slot.StartAtUtc, slot.EndAtUtc, now);
        var appointment = Appointment.CreateByStaff(
            Guid.CreateVersion7(), BookingReference.Create(), patient.PatientId, command.StaffAccountId, command.DoctorId, command.ServiceId,
            entry.Id, slot.StartAtUtc, slot.EndAtUtc, schedule.DurationMinutes, schedule.BufferMinutes, policy.TimeZone.Id, now);
        var outboxId = Guid.CreateVersion7();
        db.CalendarEntries.Add(entry);
        await db.SaveChangesAsync(cancellationToken); // 23P01 here if the interval is taken
        db.Appointments.Add(appointment);
        db.StaffBookings.Add(new StaffBookingRecord(
            Guid.CreateVersion7(), appointment.Id, command.StaffAccountId, command.IdempotencyKey, fingerprint, patient.PatientId,
            patient.Outcome == StaffPatientOutcome.Created ? StaffBookingRecord.PatientCreated : StaffBookingRecord.PatientReused, now,
            command.ImmediateReason));
        // Same confirmation event as online bookings: delivered only if an approved transport is configured, else pending.
        db.OutboxMessages.Add(new OutboxMessage(
            outboxId, OutboxMessage.AppointmentConfirmedType, $"appointment_confirmed:{appointment.Id}",
            JsonSerializer.Serialize(new AppointmentConfirmedNotification(
                outboxId, appointment.Id, appointment.Reference, appointment.PatientId, appointment.DoctorId, appointment.ServiceId,
                appointment.StartAtUtc, policy.TimeZone.Id), Json),
            now));
        await db.SaveChangesAsync(cancellationToken);

        // EDHR-002A access audit in the SAME transaction: no booking commits without its audit row (and vice versa).
        await services.GetRequiredService<IAccessAudit>().RecordAsync(
            new AccessAuditEntry(command.StaffAccountId, command.SessionId, StaffPermissions.AppointmentsManage, AccessAuditActions.Create,
                AccessAuditResources.Appointment, appointment.Id, AccessAuditOutcomes.Allowed, command.Route, command.IsImmediate ? "immediate" : "regular"),
            transaction.GetDbTransaction(), cancellationToken);
        await observer.BeforeCommitAsync(attempt, cancellationToken);

        // Immediate mode (DEC-026): the start must still be strictly after the server's now at COMMIT time, not only when
        // the slot was validated. Patient registration, lock waits and the writes above take time; if the start was
        // reached meanwhile, returning here disposes the uncommitted transaction, so the patient, calendar entry,
        // appointment, staff record and outbox message are all rolled back.
        if (command.IsImmediate && slot.StartAtUtc <= clock.GetUtcNow().UtcDateTime)
        {
            return (Fail(BookingFailure.SlotNotBookable), null);
        }

        await transaction.CommitAsync(cancellationToken);

        LogBooked(logger, appointment.Id, appointment.DoctorId, patient.Outcome == StaffPatientOutcome.Created, command.IsImmediate);
        return (new StaffBookingOutcome.Booked(appointment.Id, Replayed: false), slot);
    }

    /// <summary>
    /// Receipt from the committed rows: appointment + staff record (Booking), labels (Clinic) and the STORED patient
    /// contact (Patients), read after commit. Used for the first answer and for replays alike.
    /// </summary>
    public async Task<StaffBookingReceipt> ReceiptAsync(Guid appointmentId, string enteredName, string enteredPhone, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<BookingDbContext>();
        var appointment = await db.Appointments.AsNoTracking().SingleAsync(a => a.Id == appointmentId, cancellationToken);
        var record = await db.StaffBookings.AsNoTracking().SingleAsync(r => r.AppointmentId == appointmentId, cancellationToken);
        var labels = await services.GetRequiredService<IClinicDirectory>().GetLabelsAsync([appointment.DoctorId], [appointment.ServiceId], cancellationToken);
        var contact = await services.GetRequiredService<IPatientContactReader>().GetContactAsync(appointment.PatientId, cancellationToken);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(appointment.TimeZoneId);
        var calendarZone = await services.GetRequiredService<BookingPolicyStore>().GetTimeZoneAsync(cancellationToken) ?? zone;
        DateTimeOffset Local(DateTime utc, TimeZoneInfo z) => TimeZoneInfo.ConvertTime(new DateTimeOffset(utc, TimeSpan.Zero), z);
        var selfService = await services.GetRequiredService<IStaffPatientRegistry>()
            .HasActiveGrantAsync(appointment.PatientId, enteredPhone, cancellationToken);
        return new StaffBookingReceipt(
            appointment.Reference,
            AppointmentTransitions.ToApi(appointment.Status),
            appointment.Version,
            new AdminNamedRef(appointment.DoctorId, labels.DoctorNames.GetValueOrDefault(appointment.DoctorId)),
            new AdminNamedRef(appointment.ServiceId, labels.ServiceNames.GetValueOrDefault(appointment.ServiceId)),
            new AdminPatientRef(appointment.PatientId, contact?.FullName, contact?.PhoneE164, contact?.RecordNumber),
            record.PatientRegistration,
            string.Equals(contact?.FullName, enteredName, StringComparison.Ordinal),
            appointment.StartAtUtc,
            appointment.EndAtUtc,
            Local(appointment.StartAtUtc, zone),
            Local(appointment.StartAtUtc.AddMinutes(appointment.DurationMinutes), zone),
            appointment.DurationMinutes,
            zone.Id,
            DateOnly.FromDateTime(Local(appointment.StartAtUtc, calendarZone).DateTime),
            BookingDbContext.SourceToDatabase(appointment.Source),
            record.StaffAccountId,
            appointment.CreatedAtUtc,
            record.BookingMode,
            selfService);
    }

    private async Task<bool> IsOccupiedAsync(Guid doctorId, DateTime startUtc, DateTime endUtc, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        return await db.CalendarEntries.AsNoTracking()
            .AnyAsync(e => e.DoctorId == doctorId && e.IsActive && e.StartAtUtc < endUtc && e.EndAtUtc > startUtc, cancellationToken);
    }

    /// <summary>
    /// Every material input, hashed: the record never holds the phone or name in plaintext.
    /// <list type="bullet">
    /// <item><b>Normal booking, format v1 (unchanged since MVP-010):</b>
    ///   <c>SHA-256(UTF-8("v1|staff_booking|{doctor:D}|{service:D}|{startUtc:yyyy-MM-ddTHH:mm:ss.fffffffZ}|{phoneE164}|{fullName}"))</c>.
    ///   Byte-identical to every existing record, so historic retries keep replaying. Only its LAST field is free text
    ///   (the others have fixed formats and E.164 has no '|'), so it is unambiguous among normal bookings.</item>
    /// <item><b>Immediate booking, format v2 (MVP-014):</b> a different domain prefix, then every field length-framed,
    ///   <c>SHA-256(UTF-8("v2:staff_booking:immediate" LF + for each of [doctor, service, startUtc, phoneE164, fullName,
    ///   reason]: "{UTF-16 length}:{value}" LF))</c>. No v2 input starts with "v1|", so it never equals a v1 input, and the
    ///   length prefixes make names or reasons containing '|', ':' or newlines unambiguous. Another mode, name or reason
    ///   under the same key is always an idempotency conflict, never a replay of a different booking.</item>
    /// <item><b>With any EDHR-002B patient field, format v3:</b> its own domain prefix, every field length-framed,
    ///   <c>"v3:staff_booking:selection" LF</c> then [doctor, service, startUtc, phoneE164, fullName, reason or empty,
    ///   selected id or empty, createNew, acknowledgeDuplicate, allowSelfService, grantReason or empty]. Requests without
    ///   those fields use v1/v2 byte for byte.</item>
    /// </list>
    /// </summary>
    internal static byte[] Fingerprint(StaffBookingCommand c)
    {
        var start = c.StartAtUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", System.Globalization.CultureInfo.InvariantCulture);
        if (c.HasPatientSelection)
        {
            static string Flag(bool value) => value ? "1" : "0";
            return Framed("v3:staff_booking:selection",
            [
                c.DoctorId.ToString("D"), c.ServiceId.ToString("D"), start, c.PhoneE164, c.FullName, c.ImmediateReason ?? string.Empty,
                c.SelectedPatientId?.ToString("D") ?? string.Empty, Flag(c.CreateNewPatient), Flag(c.AcknowledgeDuplicate),
                Flag(c.AllowPhoneSelfService), c.GrantReason ?? string.Empty,
            ]);
        }

        if (!c.IsImmediate)
        {
            return SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|',
                "v1", "staff_booking", c.DoctorId.ToString("D"), c.ServiceId.ToString("D"), start, c.PhoneE164, c.FullName)));
        }

        return Framed("v2:staff_booking:" + StaffBookingRecord.ImmediateMode,
            [c.DoctorId.ToString("D"), c.ServiceId.ToString("D"), start, c.PhoneE164, c.FullName, c.ImmediateReason!]);
    }

    private static byte[] Framed(string domain, IReadOnlyList<string> fields)
    {
        var canonical = new StringBuilder(domain).Append('\n');
        foreach (var field in fields)
        {
            canonical.Append(field.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(':').Append(field).Append('\n');
        }

        return SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()));
    }

    private static StaffBookingOutcome.Failed Fail(BookingFailure failure) => new(failure);

    [LoggerMessage(Level = LogLevel.Information, Message = "Appointment {AppointmentId} booked by staff for doctor {DoctorId} (new patient: {NewPatient}, immediate: {Immediate}).")]
    private static partial void LogBooked(ILogger logger, Guid appointmentId, Guid doctorId, bool newPatient, bool immediate);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Staff booking transaction deadlocked (attempt {Attempt}); retrying the whole transaction.")]
    private static partial void LogDeadlock(ILogger logger, int attempt);
}
