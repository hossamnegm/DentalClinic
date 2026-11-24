using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DentalClinic.Modules.Booking.Availability;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.Notifications.Contracts;
using DentalClinic.Modules.Patients.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DentalClinic.Modules.Booking.Features.CreateAppointment;

/// <summary>Patient-safe receipt: ids, reference and times only.</summary>
public sealed record AppointmentReceipt(
    string Reference,
    string Status,
    Guid DoctorId,
    Guid ServiceId,
    DateTime StartAtUtc,
    DateTime EndAtUtc,
    DateTimeOffset StartLocal,
    DateTimeOffset AppointmentEndLocal,
    int DurationMinutes,
    string TimeZone);

internal sealed record CreateAppointmentCommand(Guid DoctorId, Guid ServiceId, DateTime StartAtUtc, string VerificationToken, string IdempotencyKey);

internal abstract record CreateAppointmentOutcome
{
    public sealed record Created(AppointmentReceipt Receipt) : CreateAppointmentOutcome;

    public sealed record Replayed(AppointmentReceipt Receipt) : CreateAppointmentOutcome;

    public sealed record Failed(BookingFailure Failure) : CreateAppointmentOutcome;
}

internal enum BookingFailure
{
    BookingUnavailable,
    VerificationRequired,
    IdempotencyKeyConflict,
    VerificationAlreadyUsed,
    DoctorNotFound,
    ServiceNotFound,
    ServiceNotOffered,
    DateInPast,
    DateBeyondWindow,
    SlotNotBookable,
    SlotUnavailable,
    TemporarilyUnavailable,
}

/// <summary>
/// The booking command. Design (docs in src/backend/Modules/Booking/README.md):
/// <list type="number">
/// <item>Fail closed unless availability policy, patient verification and a notification transport are configured.</item>
/// <item>Resolve the verification proof (bearer). Invalid or expired: 401.</item>
/// <item>Idempotency: an existing record for the key is replayed only for the same fingerprint AND the same proof.</item>
/// <item>Revalidate at commit time with the live schedule, policy and clock (same calculator as availability):
///   not on the schedule: 422; occupied: 409.</item>
/// <item>ONE transaction: advisory lock on the key, re-check the record, then insert calendar entry, appointment,
///   idempotency record and outbox message. All or nothing.</item>
/// <item>The exclusion constraint decides races: 23P01 is a slot conflict (409). A unique violation on the proof
///   is proof reuse (409). 40P01 (deadlock) retries the WHOLE transaction in a new scope; after the last retry it
///   is 409 only if an overlapping active entry really exists, otherwise 503.</item>
/// </list>
/// </summary>
internal sealed partial class CreateAppointmentHandler(
    IServiceScopeFactory scopes,
    IClinicScheduleReader clinic,
    IPatientVerification verification,
    IAppointmentNotificationSender notifications,
    AvailabilityPolicyProvider policies,
    IOptions<AppointmentOptions> options,
    TimeProvider clock,
    ILogger<CreateAppointmentHandler> logger)
{
    internal const int MaxAttempts = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<CreateAppointmentOutcome> HandleAsync(CreateAppointmentCommand command, CancellationToken cancellationToken)
    {
        if (policies.Get().Policy is not { } policy || !verification.IsEnabled || !notifications.IsConfigured)
        {
            return Fail(BookingFailure.BookingUnavailable);
        }

        var proofResult = await verification.ResolveProofAsync(command.VerificationToken, cancellationToken);
        if (proofResult.Proof is not { } proof)
        {
            return Fail(BookingFailure.VerificationRequired);
        }

        var fingerprint = Fingerprint(command);
        if (await ReplayAsync(command.IdempotencyKey, fingerprint, proof, cancellationToken) is { } replay)
        {
            return replay;
        }

        // ---- revalidation with live data (also done by the database for overlaps) ----
        var now = clock.GetUtcNow();
        var startUtc = command.StartAtUtc;
        var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(startUtc, policy.TimeZone));
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, policy.TimeZone).DateTime);
        if (localDate < today)
        {
            return Fail(BookingFailure.DateInPast);
        }

        if (localDate > today.AddDays(policy.MaximumDaysAhead))
        {
            return Fail(BookingFailure.DateBeyondWindow);
        }

        var lookup = await clinic.GetDayScheduleAsync(command.DoctorId, command.ServiceId, localDate, cancellationToken);
        switch (lookup.Status)
        {
            case ScheduleLookupStatus.DoctorNotFound: return Fail(BookingFailure.DoctorNotFound);
            case ScheduleLookupStatus.ServiceNotFound: return Fail(BookingFailure.ServiceNotFound);
            case ScheduleLookupStatus.ServiceNotOfferedByDoctor: return Fail(BookingFailure.ServiceNotOffered);
        }

        var schedule = lookup.Schedule!;
        var slot = AvailabilityCalculator.Calculate(schedule, policy, [], now).FirstOrDefault(s => s.StartAtUtc == startUtc);
        if (slot is null)
        {
            return Fail(BookingFailure.SlotNotBookable); // not a schedule slot: hours, closure, grid, buffer, lead time, DST
        }

        if (await IsOccupiedAsync(command.DoctorId, slot.StartAtUtc, slot.EndAtUtc, cancellationToken))
        {
            return Fail(BookingFailure.SlotUnavailable);
        }

        // ---- one transaction per attempt; the database arbitrates ----
        return await ExecuteWithRetryAsync(
            () => CommitAsync(command, fingerprint, proof, schedule, slot, policy.TimeZone, cancellationToken),
            () => IsOccupiedAsync(command.DoctorId, slot.StartAtUtc, slot.EndAtUtc, cancellationToken),
            () => ReplayAsync(command.IdempotencyKey, fingerprint, proof, cancellationToken),
            delay => Task.Delay(delay, cancellationToken),
            attempt => LogDeadlock(logger, attempt));
    }

    /// <summary>
    /// Runs complete attempts and classifies PostgreSQL errors precisely (never a broad exception → 409 mapping):
    /// <list type="bullet">
    /// <item>23P01 on <c>ex_calendar_entries_doctor_no_overlap</c>: slot conflict (409).</item>
    /// <item>23505 on the appointment's proof id: proof already spent (409).</item>
    /// <item>23505 on the idempotency key (defensive; the advisory lock prevents it): answer as a replay check.</item>
    /// <item>23505 on the booking reference: new attempt (new random reference).</item>
    /// <item>40P01 deadlock: transient. The WHOLE attempt is retried (each attempt has its own scope, DbContext and
    ///   transaction) with bounded backoff. After the last attempt the result is 409 only if an overlapping active
    ///   entry really exists now; otherwise 503 (retry with the same Idempotency-Key is safe).</item>
    /// <item>Anything else propagates (500 problem without details).</item>
    /// </list>
    /// </summary>
    internal static async Task<CreateAppointmentOutcome> ExecuteWithRetryAsync(
        Func<Task<CreateAppointmentOutcome>> attempt,
        Func<Task<bool>> isOccupied,
        Func<Task<CreateAppointmentOutcome?>> replay,
        Func<TimeSpan, Task> delay,
        Action<int>? onDeadlock = null)
    {
        for (var number = 1; ; number++)
        {
            try
            {
                return await attempt();
            }
            catch (Exception ex) when (FindPostgres(ex) is { SqlState: PostgresErrorCodes.ExclusionViolation, ConstraintName: "ex_calendar_entries_doctor_no_overlap" })
            {
                return Fail(BookingFailure.SlotUnavailable);
            }
            catch (Exception ex) when (FindPostgres(ex) is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ix_appointments_verification_proof_id" })
            {
                return Fail(BookingFailure.VerificationAlreadyUsed);
            }
            catch (Exception ex) when (FindPostgres(ex) is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ix_idempotency_records_key" })
            {
                return await replay() ?? Fail(BookingFailure.TemporarilyUnavailable);
            }
            catch (Exception ex) when (FindPostgres(ex) is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ix_appointments_reference" }
                                       && number < MaxAttempts)
            {
                // 50-bit reference collision: astronomically rare; the next attempt draws a new reference.
            }
            catch (Exception ex) when (FindPostgres(ex) is { SqlState: PostgresErrorCodes.DeadlockDetected })
            {
                onDeadlock?.Invoke(number);
                if (number >= MaxAttempts)
                {
                    return await isOccupied() ? Fail(BookingFailure.SlotUnavailable) : Fail(BookingFailure.TemporarilyUnavailable);
                }

                await delay(Backoff(number));
            }
        }
    }

    /// <summary>One complete attempt in its own scope, DbContext and transaction.</summary>
    private async Task<CreateAppointmentOutcome> CommitAsync(
        CreateAppointmentCommand command, byte[] fingerprint, VerifiedProof proof, DoctorDaySchedule schedule,
        AvailableSlot slot, TimeZoneInfo timeZone, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        var now = clock.GetUtcNow().UtcDateTime;

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // Same key → serialized until commit; then the second request sees the first one's record.
        await db.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({"idempotency:" + command.IdempotencyKey}, 0))", cancellationToken);
        var existing = await db.IdempotencyRecords.AsNoTracking().SingleOrDefaultAsync(r => r.Key == command.IdempotencyKey, cancellationToken);
        if (existing is not null)
        {
            return Replay(existing, fingerprint, proof);
        }

        var entry = new CalendarEntry(command.DoctorId, CalendarEntryKind.Appointment, slot.StartAtUtc, slot.EndAtUtc, now);
        var appointment = new Appointment(
            Guid.CreateVersion7(), BookingReference.Create(), proof.PatientId, proof.ProofId, command.DoctorId, command.ServiceId,
            entry.Id, slot.StartAtUtc, slot.EndAtUtc, schedule.DurationMinutes, schedule.BufferMinutes, timeZone.Id, now);
        var receipt = new AppointmentReceipt(
            appointment.Reference, "confirmed", appointment.DoctorId, appointment.ServiceId, appointment.StartAtUtc, appointment.EndAtUtc,
            slot.StartLocal,
            // Converted from UTC (not StartLocal + duration) so an end at a DST transition shows the real wall time.
            TimeZoneInfo.ConvertTime(new DateTimeOffset(slot.StartAtUtc.AddMinutes(schedule.DurationMinutes), TimeSpan.Zero), timeZone),
            schedule.DurationMinutes, timeZone.Id);
        var outboxId = Guid.CreateVersion7();
        var payload = new AppointmentConfirmedNotification(
            outboxId, appointment.Id, appointment.Reference, appointment.PatientId, appointment.DoctorId, appointment.ServiceId,
            appointment.StartAtUtc, timeZone.Id);

        db.CalendarEntries.Add(entry);
        await db.SaveChangesAsync(cancellationToken); // 23P01 here if the interval is taken
        db.Appointments.Add(appointment);
        db.IdempotencyRecords.Add(new IdempotencyRecord(
            Guid.CreateVersion7(), command.IdempotencyKey, fingerprint, proof.ProofId, proof.PatientId, appointment.Id,
            201, JsonSerializer.Serialize(receipt, Json), now, now.AddHours(options.Value.IdempotencyRetentionHours)));
        db.OutboxMessages.Add(new OutboxMessage(
            outboxId, OutboxMessage.AppointmentConfirmedType, $"appointment_confirmed:{appointment.Id}",
            JsonSerializer.Serialize(payload, Json), now));
        await db.SaveChangesAsync(cancellationToken); // 23505 on the proof if it was already spent
        await transaction.CommitAsync(cancellationToken);

        LogBooked(logger, appointment.Id, appointment.DoctorId);
        return new CreateAppointmentOutcome.Created(receipt);
    }

    /// <summary>Replay of a committed request, outside the transaction (fast path).</summary>
    private async Task<CreateAppointmentOutcome?> ReplayAsync(string key, byte[] fingerprint, VerifiedProof proof, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        var existing = await db.IdempotencyRecords.AsNoTracking().SingleOrDefaultAsync(r => r.Key == key, cancellationToken);
        return existing is null ? null : Replay(existing, fingerprint, proof);
    }

    private static CreateAppointmentOutcome Replay(IdempotencyRecord record, byte[] fingerprint, VerifiedProof proof) =>
        record.VerificationProofId == proof.ProofId && CryptographicOperations.FixedTimeEquals(record.RequestFingerprint, fingerprint)
            ? new CreateAppointmentOutcome.Replayed(JsonSerializer.Deserialize<AppointmentReceipt>(record.ResponseBody, Json)!)
            : Fail(BookingFailure.IdempotencyKeyConflict);

    private async Task<bool> IsOccupiedAsync(Guid doctorId, DateTime startUtc, DateTime endUtc, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        return await db.CalendarEntries.AsNoTracking()
            .AnyAsync(e => e.DoctorId == doctorId && e.IsActive && e.StartAtUtc < endUtc && e.EndAtUtc > startUtc, cancellationToken);
    }

    internal static byte[] Fingerprint(CreateAppointmentCommand command) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(
            $"v1|{command.DoctorId:D}|{command.ServiceId:D}|{command.StartAtUtc.ToUniversalTime():yyyy-MM-ddTHH:mm:ss.fffffffZ}"));

    internal static PostgresException? FindPostgres(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres)
            {
                return postgres;
            }
        }

        return null;
    }

    internal static TimeSpan Backoff(int attempt) =>
        TimeSpan.FromMilliseconds((25 << (attempt - 1)) + RandomNumberGenerator.GetInt32(0, 25));

    private static CreateAppointmentOutcome.Failed Fail(BookingFailure failure) => new(failure);

    [LoggerMessage(Level = LogLevel.Information, Message = "Appointment {AppointmentId} booked for doctor {DoctorId}.")]
    private static partial void LogBooked(ILogger logger, Guid appointmentId, Guid doctorId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Booking transaction deadlocked (attempt {Attempt}); retrying the whole transaction.")]
    private static partial void LogDeadlock(ILogger logger, int attempt);
}

/// <summary>
/// Whether online booking may be offered: availability policy, patient verification and a notification transport
/// are all configured. Pure configuration check: it never touches the database (the capabilities endpoint must
/// answer even without one).
/// </summary>
internal sealed class BookingReadiness(
    AvailabilityPolicyProvider policies, IPatientVerification verification, IAppointmentNotificationSender notifications)
{
    public bool IsEnabled => policies.IsConfigured && verification.IsEnabled && notifications.IsConfigured;
}

/// <summary>Configuration section <c>Booking:Appointments</c> (technical settings with safe defaults).</summary>
public sealed class AppointmentOptions
{
    public const string SectionName = "Booking:Appointments";

    /// <summary>How long an idempotency key and its stored receipt are kept (1–168 hours). Replays also need a valid proof.</summary>
    public int IdempotencyRetentionHours { get; set; } = 24;

    /// <summary>POST /api/appointments per client IP per minute (1–600).</summary>
    public int RequestsPerMinutePerClient { get; set; } = 10;
}
