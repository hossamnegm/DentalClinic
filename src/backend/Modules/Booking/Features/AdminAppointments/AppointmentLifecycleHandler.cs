using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DentalClinic.Modules.Booking.Availability;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Features.CreateAppointment;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.IdentityAccess.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DentalClinic.Modules.Booking.Features.AdminAppointments;

/// <summary>Result of a committed staff change (no patient name or phone; also stored for idempotent replay).</summary>
public sealed record AppointmentChangeResult(
    string Reference,
    string Status,
    int Version,
    DateTime StartAtUtc,
    DateTime OccupiedUntilUtc,
    DateTimeOffset StartLocal,
    DateTimeOffset AppointmentEndLocal,
    Guid HistoryId);

internal sealed record LifecycleCommand(
    AppointmentAction Action,
    string Reference,
    Guid StaffAccountId,
    string IdempotencyKey,
    int ExpectedVersion,
    AppointmentStatus? TargetStatus,
    DateTime? NewStartAtUtc,
    string? Reason)
{
    /// <summary>EDHR-002A: the staff session, revalidated (with the account) inside the transaction.</summary>
    public Guid SessionId { get; init; }

    /// <summary>EDHR-002A: audit route template of the calling endpoint.</summary>
    public string? Route { get; init; }
}

internal enum LifecycleFailure
{
    AppointmentNotFound,
    IdempotencyKeyConflict,
    VersionMismatch,
    InvalidTransition,
    NoShowGraceNotElapsed,
    NotReschedulable,
    UnchangedStart,
    ServiceDurationChanged,
    SchedulingUnavailable,
    DoctorNotFound,
    ServiceNotFound,
    ServiceNotOffered,
    DateInPast,
    DateBeyondWindow,
    SlotNotBookable,
    SlotUnavailable,
    TemporarilyUnavailable,
}

internal abstract record LifecycleOutcome
{
    public sealed record Succeeded(AppointmentChangeResult Result, bool Replayed) : LifecycleOutcome;

    public sealed record Failed(LifecycleFailure Failure) : LifecycleOutcome;

    /// <summary>EDHR-002A: the session/account no longer grants <paramref name="Permission"/> (revalidated in the transaction).</summary>
    public sealed record Forbidden(string Permission) : LifecycleOutcome;
}

/// <summary>Test seam: runs inside each attempt after all locks are held and validation passed, before the writes.</summary>
internal interface ILifecycleAttemptObserver
{
    Task BeforeWriteAsync(LifecycleCommand command, int attempt, CancellationToken cancellationToken);
}

internal sealed class NoOpLifecycleAttemptObserver : ILifecycleAttemptObserver
{
    public Task BeforeWriteAsync(LifecycleCommand command, int attempt, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class AdminOperationOptions
{
    public const string SectionName = "Booking:AdminOperations";

    /// <summary>How long a staff Idempotency-Key is remembered (1–168 h). Technical setting, not clinic policy.</summary>
    public int IdempotencyRetentionHours { get; set; } = 24;
}

/// <summary>
/// Staff appointment commands (MVP-006, proposed DEC-019): status change, cancellation and rescheduling. Each attempt
/// is ONE PostgreSQL transaction that, in this fixed lock order, takes
/// <list type="number">
/// <item>reschedule only: the global policy lock in SHARED mode (<see cref="BookingPolicyLock"/>, MVP-012) as the FIRST
///   lock, before the key lock and the row locks; the policy is read later, after the row locks, still under it;</item>
/// <item>an advisory lock on (staff account, Idempotency-Key): twins are serialized, the loser replays;</item>
/// <item>reschedule only: the doctor's shared schedule lock (<see cref="ClinicScheduleLock"/>), as booking does;</item>
/// <item>the appointment row (<c>FOR UPDATE</c>), then its calendar entry row (<c>FOR UPDATE</c>);</item>
/// </list>
/// then validates with a fresh clock, policy and schedule, and writes appointment + calendar entry + history + outbox
/// event + idempotency record together. A failure anywhere rolls everything back: a failed reschedule keeps the
/// original slot, a failed cancellation frees nothing. The exclusion constraint remains the final overlap arbiter
/// (23P01 → 409); deadlocks (40P01) retry the whole transaction, bounded.
/// </summary>
internal sealed partial class AppointmentLifecycleHandler(
    IServiceScopeFactory scopes,
    ILifecycleAttemptObserver observer,
    IOptions<AdminOperationOptions> options,
    TimeProvider clock,
    ILogger<AppointmentLifecycleHandler> logger)
{
    internal const int MaxAttempts = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<LifecycleOutcome> HandleAsync(LifecycleCommand command, CancellationToken cancellationToken)
    {
        var fingerprint = Fingerprint(command);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await CommitAsync(command, fingerprint, attempt, cancellationToken);
            }
            catch (Exception ex) when (CreateAppointmentHandler.FindPostgres(ex) is { SqlState: PostgresErrorCodes.ExclusionViolation, ConstraintName: "ex_calendar_entries_doctor_no_overlap" })
            {
                return Fail(LifecycleFailure.SlotUnavailable);
            }
            catch (Exception ex) when (CreateAppointmentHandler.FindPostgres(ex) is { SqlState: PostgresErrorCodes.DeadlockDetected })
            {
                LogDeadlock(logger, attempt);
                if (attempt >= MaxAttempts)
                {
                    return Fail(LifecycleFailure.TemporarilyUnavailable);
                }

                await Task.Delay(CreateAppointmentHandler.Backoff(attempt), cancellationToken);
            }
        }
    }

    private async Task<LifecycleOutcome> CommitAsync(LifecycleCommand command, byte[] fingerprint, int attempt, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<BookingDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // 0. Reschedule validates against the policy (DEC-024): shared policy lock FIRST, before every other lock, so
        //    this transaction never waits for it while holding the key, schedule or row locks. Status changes and
        //    cancellations never read the policy and do not take it.
        if (command.Action == AppointmentAction.Rescheduled)
        {
            await BookingPolicyLock.AcquireSharedAsync(db.Database, cancellationToken);
        }

        // 1. Idempotency: same staff + key serialized until commit.
        await db.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({"admin-op:" + command.StaffAccountId.ToString("N") + ":" + command.IdempotencyKey}, 0))",
            cancellationToken);

        // 1b. EDHR-002A: current access, revalidated in THIS transaction (account row share-locked until commit, so a
        //     concurrent role revocation, disable or session revocation cannot commit in between). Replays too.
        var required = command is { Action: AppointmentAction.StatusChanged, TargetStatus: { } wanted }
            ? AppointmentActionPermissions.For(wanted)
            : StaffPermissions.AppointmentsManage;
        var access = await services.GetRequiredService<IStaffAccessGuard>()
            .RevalidateAsync(command.StaffAccountId, command.SessionId, transaction.GetDbTransaction(), cancellationToken);
        if (access?.Has(required) != true)
        {
            return new LifecycleOutcome.Forbidden(required);
        }

        var nowOffset = clock.GetUtcNow();
        var now = nowOffset.UtcDateTime;
        var existing = await db.AdminOperations.AsNoTracking()
            .SingleOrDefaultAsync(o => o.StaffAccountId == command.StaffAccountId && o.Key == command.IdempotencyKey, cancellationToken);
        if (existing is not null)
        {
            if (existing.ExpiresAtUtc <= now || !CryptographicOperations.FixedTimeEquals(existing.RequestFingerprint, fingerprint))
            {
                return Fail(LifecycleFailure.IdempotencyKeyConflict);
            }

            await AuditAsync(services, command, required, existing.AppointmentId, "replay", transaction.GetDbTransaction(), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new LifecycleOutcome.Succeeded(JsonSerializer.Deserialize<AppointmentChangeResult>(existing.ResponseBody, Json)!, Replayed: true);
        }

        // 2. Schedule lock before row locks (same order as booking). The doctor of an appointment never changes.
        var doctorId = await db.Appointments.AsNoTracking()
            .Where(a => a.Reference == command.Reference)
            .Select(a => (Guid?)a.DoctorId)
            .SingleOrDefaultAsync(cancellationToken);
        if (doctorId is null)
        {
            return Fail(LifecycleFailure.AppointmentNotFound);
        }

        if (command.Action == AppointmentAction.Rescheduled)
        {
            await db.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock_shared(hashtextextended({ClinicScheduleLock.KeyFor(doctorId.Value)}, 0))", cancellationToken);
        }

        // 3. Row locks: appointment, then its calendar entry.
        var appointment = await db.Appointments
            .FromSql($"SELECT * FROM booking.appointments WHERE reference = {command.Reference} FOR UPDATE")
            .SingleAsync(cancellationToken);
        var entry = await db.CalendarEntries
            .FromSql($"SELECT * FROM booking.calendar_entries WHERE id = {appointment.CalendarEntryId} FOR UPDATE")
            .SingleAsync(cancellationToken);

        if (appointment.Version != command.ExpectedVersion)
        {
            return Fail(LifecycleFailure.VersionMismatch);
        }

        // Fresh server clock AFTER the replay check and the row/version locks (MVP-014): time rules (No-show grace,
        // reschedule) are judged at the moment the change is decided, never by the client.
        nowOffset = clock.GetUtcNow();
        now = nowOffset.UtcDateTime;

        var fromStatus = appointment.Status;
        var fromStart = appointment.StartAtUtc;
        var fromEnd = appointment.EndAtUtc;
        var fromTimeZoneId = appointment.TimeZoneId;

        // 4. Validate and apply in memory.
        switch (command.Action)
        {
            case AppointmentAction.StatusChanged:
                if (command.TargetStatus is not { } target || target == AppointmentStatus.Cancelled || !AppointmentTransitions.IsAllowed(fromStatus, target))
                {
                    return Fail(LifecycleFailure.InvalidTransition);
                }

                // No-show (DEC-026): only from Confirmed (checked above) and only once start + 15 min has elapsed.
                if (target == AppointmentStatus.NoShow && !NoShowPolicy.IsEligible(appointment.StartAtUtc, now))
                {
                    return Fail(LifecycleFailure.NoShowGraceNotElapsed);
                }

                appointment.ChangeStatus(target, now);
                break; // occupancy stays: check-in / in progress / completed / no-show never reopen capacity

            case AppointmentAction.Cancelled:
                if (!AppointmentTransitions.IsAllowed(fromStatus, AppointmentStatus.Cancelled))
                {
                    return Fail(LifecycleFailure.InvalidTransition);
                }

                appointment.ChangeStatus(AppointmentStatus.Cancelled, now);
                entry.Deactivate(now); // frees the interval only if this whole transaction commits
                break;

            case AppointmentAction.Rescheduled:
                var check = await ValidateRescheduleAsync(appointment, command.NewStartAtUtc!.Value, nowOffset, services, cancellationToken);
                if (check.Failure is { } failure)
                {
                    return Fail(failure);
                }

                // The new interval was validated in the CURRENT clinic zone: it becomes the appointment's zone.
                appointment.Reschedule(check.Slot!.StartAtUtc, check.Slot.EndAtUtc, check.TimeZone!.Id, now);
                entry.Move(check.Slot.StartAtUtc, check.Slot.EndAtUtc, now);
                break;
        }

        await observer.BeforeWriteAsync(command, attempt, cancellationToken);

        // Every surface (receipt, event, admin views) uses the appointment's stored zone (DEC-019 invariant).
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(appointment.TimeZoneId);

        // 5. Writes: history + outbox event + idempotency record, all in this transaction.
        var operationId = Guid.CreateVersion7();
        var historyId = Guid.CreateVersion7();
        var messageId = Guid.CreateVersion7();
        var result = new AppointmentChangeResult(
            appointment.Reference,
            AppointmentTransitions.ToApi(appointment.Status),
            appointment.Version,
            appointment.StartAtUtc,
            appointment.EndAtUtc,
            TimeZoneInfo.ConvertTime(new DateTimeOffset(appointment.StartAtUtc, TimeSpan.Zero), timeZone),
            TimeZoneInfo.ConvertTime(new DateTimeOffset(appointment.StartAtUtc.AddMinutes(appointment.DurationMinutes), TimeSpan.Zero), timeZone),
            historyId);

        db.AppointmentHistory.Add(new AppointmentHistoryEntry(
            historyId, appointment.Id, operationId, command.Action, command.StaffAccountId, fromStatus, appointment.Status,
            fromStart, fromEnd, appointment.StartAtUtc, appointment.EndAtUtc, command.Reason, appointment.Version, now,
            fromTimeZoneId, appointment.TimeZoneId));
        db.OutboxMessages.Add(new OutboxMessage(
            messageId,
            LifecycleEvents.TypeFor(command.Action),
            $"appointment_change:{historyId}",
            JsonSerializer.Serialize(new AppointmentChangedEvent(
                messageId, appointment.Id, appointment.Reference, appointment.PatientId, appointment.DoctorId, appointment.ServiceId,
                BookingDbContext.ActionToDatabase(command.Action), AppointmentTransitions.ToApi(fromStatus), AppointmentTransitions.ToApi(appointment.Status),
                fromStart, appointment.StartAtUtc, timeZone.Id, now), Json),
            now));
        db.AdminOperations.Add(new AdminOperationRecord(
            operationId, command.StaffAccountId, command.IdempotencyKey, command.Action, appointment.Id, fingerprint,
            JsonSerializer.Serialize(result, Json), now, now.AddHours(options.Value.IdempotencyRetentionHours)));

        await db.SaveChangesAsync(cancellationToken); // 23P01 here if the moved interval overlaps

        // EDHR-002A access audit in the SAME transaction: no change commits without its audit row (and vice versa).
        await AuditAsync(services, command, required, appointment.Id,
            command.Action == AppointmentAction.StatusChanged ? result.Status : null, transaction.GetDbTransaction(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        LogChanged(logger, appointment.Id, BookingDbContext.ActionToDatabase(command.Action), appointment.Version);
        return new LifecycleOutcome.Succeeded(result, Replayed: false);
    }

    internal static string AuditAction(AppointmentAction action) => action switch
    {
        AppointmentAction.Cancelled => AccessAuditActions.Cancel,
        AppointmentAction.Rescheduled => AccessAuditActions.Reschedule,
        _ => AccessAuditActions.StatusChange,
    };

    private static Task AuditAsync(
        IServiceProvider services, LifecycleCommand command, string permission, Guid appointmentId, string? detail,
        DbTransaction transaction, CancellationToken cancellationToken) =>
        services.GetRequiredService<IAccessAudit>().RecordAsync(
            new AccessAuditEntry(command.StaffAccountId, command.SessionId, permission, AuditAction(command.Action),
                AccessAuditResources.Appointment, appointmentId, AccessAuditOutcomes.Allowed, command.Route, detail),
            transaction, cancellationToken);

    private sealed record RescheduleCheck(LifecycleFailure? Failure, AvailableSlot? Slot, TimeZoneInfo? TimeZone);

    /// <summary>
    /// MVP rule: only Confirmed appointments that have not started move, to a start that is bookable NOW under the
    /// current policy, schedule, closures, grid, lead time, window and DST, keeping the booked duration and buffer.
    /// </summary>
    private async Task<RescheduleCheck> ValidateRescheduleAsync(
        Appointment appointment, DateTime newStartUtc, DateTimeOffset nowOffset, IServiceProvider services, CancellationToken cancellationToken)
    {
        static RescheduleCheck No(LifecycleFailure failure) => new(failure, null, null);

        if (appointment.Status != AppointmentStatus.Confirmed || appointment.StartAtUtc <= nowOffset.UtcDateTime)
        {
            return No(LifecycleFailure.NotReschedulable);
        }

        if (newStartUtc == appointment.StartAtUtc)
        {
            return No(LifecycleFailure.UnchangedStart);
        }

        // Fresh read; the shared policy lock is held since the start of this transaction.
        if ((await services.GetRequiredService<BookingPolicyStore>().GetPolicyAsync(cancellationToken)).Policy is not { } policy)
        {
            return No(LifecycleFailure.SchedulingUnavailable);
        }

        var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(newStartUtc, policy.TimeZone));
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowOffset, policy.TimeZone).DateTime);
        if (localDate < today)
        {
            return No(LifecycleFailure.DateInPast);
        }

        if (localDate > today.AddDays(policy.MaximumDaysAhead))
        {
            return No(LifecycleFailure.DateBeyondWindow);
        }

        var lookup = await services.GetRequiredService<IClinicScheduleReader>()
            .GetDayScheduleAsync(appointment.DoctorId, appointment.ServiceId, localDate, cancellationToken);
        switch (lookup.Status)
        {
            case ScheduleLookupStatus.DoctorNotFound: return No(LifecycleFailure.DoctorNotFound);
            case ScheduleLookupStatus.ServiceNotFound: return No(LifecycleFailure.ServiceNotFound);
            case ScheduleLookupStatus.ServiceNotOfferedByDoctor: return No(LifecycleFailure.ServiceNotOffered);
        }

        var schedule = lookup.Schedule!;
        if (schedule.DurationMinutes != appointment.DurationMinutes || schedule.BufferMinutes != appointment.BufferMinutes)
        {
            return No(LifecycleFailure.ServiceDurationChanged); // never silently change the booked treatment length
        }

        var slot = AvailabilityCalculator.Calculate(schedule, policy, [], nowOffset).FirstOrDefault(s => s.StartAtUtc == newStartUtc);
        return slot is null ? No(LifecycleFailure.SlotNotBookable) : new RescheduleCheck(null, slot, policy.TimeZone);
    }

    internal static byte[] Fingerprint(LifecycleCommand c) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|',
            "v1",
            BookingDbContext.ActionToDatabase(c.Action),
            c.Reference,
            c.ExpectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            c.TargetStatus is { } t ? AppointmentTransitions.ToApi(t) : "-",
            c.NewStartAtUtc is { } s ? s.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture) : "-",
            c.Reason ?? "-")));

    private static LifecycleOutcome.Failed Fail(LifecycleFailure failure) => new(failure);

    [LoggerMessage(Level = LogLevel.Information, Message = "Appointment {AppointmentId} {Action} by staff (version {Version}).")]
    private static partial void LogChanged(ILogger logger, Guid appointmentId, string action, int version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Appointment change transaction deadlocked (attempt {Attempt}); retrying the whole transaction.")]
    private static partial void LogDeadlock(ILogger logger, int attempt);
}
