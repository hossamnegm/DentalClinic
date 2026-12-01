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
using Microsoft.EntityFrameworkCore.Storage;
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

    /// <summary>MVP-014: an immediate staff booking must start today (clinic-local), strictly after the server's now.</summary>
    ImmediateBookingNotSameDay,
}

/// <summary>
/// Test seam: called inside every commit attempt right after the policy lock, the idempotency-key lock and the doctor
/// schedule lock are held and BEFORE any validation read (including the policy read). Production registers <see cref="NoOpBookingAttemptObserver"/>.
/// Tests use it to change schedules, advance the clock or force a deadlock between preflight and commit.
/// </summary>
internal interface IBookingAttemptObserver
{
    Task OnLocksAcquiredAsync(int attempt, CancellationToken cancellationToken);
}

internal sealed class NoOpBookingAttemptObserver : IBookingAttemptObserver
{
    public Task OnLocksAcquiredAsync(int attempt, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// The booking command. Design (docs in src/backend/Modules/Booking/README.md):
/// <list type="number">
/// <item><b>Preflight</b> (no locks, nothing trusted for the write): fail closed unless booking is configured;
///   authenticate the proof (expired proofs are accepted ONLY to replay an identical committed request within the
///   receipt retention window); fast-path replay.</item>
/// <item><b>Each commit attempt</b> has its own scope, DbContext and transaction and, in this order:
///   <list type="number">
///   <item>takes the global policy lock in SHARED mode (<see cref="BookingPolicyLock"/>, MVP-012): a policy edit
///     cannot commit while this attempt validates, and the policy is read only after this lock;</item>
///   <item>locks the idempotency key (exclusive advisory lock) and re-checks the record (replay / 409);</item>
///   <item>locks the doctor's schedule in SHARED mode (<see cref="ClinicScheduleLock"/>): schedule writers take it
///     exclusively, so nothing read below can change until this transaction commits;</item>
///   <item>with a FRESH clock, policy, proof, eligibility, schedule and closures, recomputes the slot (lead time,
///     window, duration + buffer, DST) and the occupied interval;</item>
///   <item>inserts calendar entry → appointment + idempotency record + outbox message, then commits.</item>
///   </list></item>
/// <item>The exclusion constraint is the final arbiter of overlaps (23P01 → 409). 40P01 retries the WHOLE attempt,
///   so a retry never reuses a stale schedule, slot, clock or proof.</item>
/// </list>
/// </summary>
internal sealed partial class CreateAppointmentHandler(
    IServiceScopeFactory scopes,
    IPatientVerification verification,
    BookingReadiness readiness,
    IBookingAttemptObserver observer,
    IOptions<AppointmentOptions> options,
    TimeProvider clock,
    ILogger<CreateAppointmentHandler> logger)
{
    internal const int MaxAttempts = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<CreateAppointmentOutcome> HandleAsync(CreateAppointmentCommand command, CancellationToken cancellationToken)
    {
        if (!await readiness.IsEnabledAsync(cancellationToken))
        {
            return Fail(BookingFailure.BookingUnavailable);
        }

        // ---- preflight: authenticate and fast-path replay (no decision about the slot is taken here) ----
        var authenticated = await verification.AuthenticateProofForReplayAsync(command.VerificationToken, cancellationToken);
        if (authenticated.Proof is not { } proof)
        {
            return Fail(BookingFailure.VerificationRequired);
        }

        var fingerprint = Fingerprint(command);
        if (await ReplayAsync(command.IdempotencyKey, fingerprint, proof.ProofId, cancellationToken) is { } replay)
        {
            return replay; // an identical committed request: allowed even after the proof expired
        }

        if (proof.IsExpired(clock.GetUtcNow().UtcDateTime))
        {
            return Fail(BookingFailure.VerificationRequired); // an expired proof never creates anything
        }

        // ---- commit attempts: every attempt revalidates everything with fresh data under the locks ----
        AvailableSlot? lastSlot = null;
        return await ExecuteWithRetryAsync(
            async attempt =>
            {
                var (outcome, slot) = await CommitAsync(command, fingerprint, attempt, cancellationToken);
                lastSlot = slot ?? lastSlot;
                return outcome;
            },
            () => lastSlot is { } slot ? IsOccupiedAsync(command.DoctorId, slot.StartAtUtc, slot.EndAtUtc, cancellationToken) : Task.FromResult(false),
            () => ReplayAsync(command.IdempotencyKey, fingerprint, proof.ProofId, cancellationToken),
            delay => Task.Delay(delay, cancellationToken),
            number => LogDeadlock(logger, number));
    }

    /// <summary>
    /// Runs complete attempts and classifies PostgreSQL errors precisely (never a broad exception → 409 mapping):
    /// <list type="bullet">
    /// <item>23P01 on <c>ex_calendar_entries_doctor_no_overlap</c>: slot conflict (409).</item>
    /// <item>23505 on the appointment's proof id: proof already spent (409).</item>
    /// <item>23505 on the idempotency key (defensive; the advisory lock prevents it): answer as a replay check.</item>
    /// <item>23505 on the booking reference: new attempt (new random reference).</item>
    /// <item>40P01 deadlock: transient. The WHOLE attempt is retried (each attempt has its own scope, DbContext,
    ///   transaction, clock reading and validation) with bounded backoff. After the last attempt the result is 409
    ///   only if an overlapping active entry really exists now; otherwise 503 (retry with the same key is safe).</item>
    /// <item>Anything else propagates (500 problem without details).</item>
    /// </list>
    /// </summary>
    internal static async Task<CreateAppointmentOutcome> ExecuteWithRetryAsync(
        Func<int, Task<CreateAppointmentOutcome>> attempt,
        Func<Task<bool>> isOccupied,
        Func<Task<CreateAppointmentOutcome?>> replay,
        Func<TimeSpan, Task> delay,
        Action<int>? onDeadlock = null)
    {
        for (var number = 1; ; number++)
        {
            try
            {
                return await attempt(number);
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

    /// <summary>
    /// One complete attempt: locks, fresh validation, writes, commit. Returns the outcome and the slot it validated
    /// (null when validation stopped earlier). Any early return disposes the transaction (rollback).
    /// </summary>
    private async Task<(CreateAppointmentOutcome Outcome, AvailableSlot? Slot)> CommitAsync(
        CreateAppointmentCommand command, byte[] fingerprint, int attempt, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<BookingDbContext>();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // 0. Policy protocol (DEC-024): shared, FIRST lock of the transaction, held until commit.
        await BookingPolicyLock.AcquireSharedAsync(db.Database, cancellationToken);

        // 1. Same key → serialized until commit; a twin that committed first is answered as a replay or a conflict.
        await db.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({"idempotency:" + command.IdempotencyKey}, 0))", cancellationToken);

        // 2. Schedule synchronization contract: shared lock; schedule writers take it exclusively (ClinicScheduleLock).
        await db.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock_shared(hashtextextended({ClinicScheduleLock.KeyFor(command.DoctorId)}, 0))", cancellationToken);

        await observer.OnLocksAcquiredAsync(attempt, cancellationToken);

        // 3. Fresh clock, policy and proof for THIS attempt.
        var nowOffset = clock.GetUtcNow();
        var now = nowOffset.UtcDateTime;
        var proofResult = await services.GetRequiredService<IPatientVerification>()
            .AuthenticateProofForReplayAsync(command.VerificationToken, cancellationToken);
        if (proofResult.Proof is not { } proof)
        {
            return (Fail(BookingFailure.VerificationRequired), null);
        }

        var existing = await db.IdempotencyRecords.AsNoTracking().SingleOrDefaultAsync(r => r.Key == command.IdempotencyKey, cancellationToken);
        if (existing is not null)
        {
            return (Replay(existing, fingerprint, proof.ProofId, now) ?? Fail(BookingFailure.IdempotencyKeyConflict), null);
        }

        if (proof.IsExpired(now))
        {
            return (Fail(BookingFailure.VerificationRequired), null);
        }

        // EDHR-002B: a NEW booking also needs a channel grant (verified phone → the proof's record) that existed when
        // the proof was issued and is still active; it stays share-locked until commit, so a revocation cannot slip in.
        // After phone-sharing activation the record must also not be quarantined (same lock protection).
        if (!await services.GetRequiredService<IPatientChannelAuthority>()
                .MayBookAsync(proof.ProofId, proof.PatientId, transaction.GetDbTransaction(), cancellationToken))
        {
            return (Fail(BookingFailure.VerificationRequired), null);
        }

        // Fresh read under the policy lock (READ COMMITTED: this statement sees every committed edit).
        if ((await services.GetRequiredService<BookingPolicyStore>().GetPolicyAsync(cancellationToken)).Policy is not { } policy)
        {
            return (Fail(BookingFailure.BookingUnavailable), null);
        }

        // 4. Fresh eligibility, schedule, closures, window, lead time, grid, duration + buffer and DST.
        var startUtc = command.StartAtUtc;
        var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(startUtc, policy.TimeZone));
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowOffset, policy.TimeZone).DateTime);
        if (localDate < today)
        {
            return (Fail(BookingFailure.DateInPast), null);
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
        var slot = AvailabilityCalculator.Calculate(schedule, policy, [], nowOffset).FirstOrDefault(s => s.StartAtUtc == startUtc);
        if (slot is null)
        {
            return (Fail(BookingFailure.SlotNotBookable), null); // hours, closure, grid, buffer, lead time, window, DST
        }

        // 5. Writes. The exclusion constraint decides overlaps with every other active entry (23P01).
        var timeZone = policy.TimeZone;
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
        return (new CreateAppointmentOutcome.Created(receipt), slot);
    }

    /// <summary>
    /// Fast-path replay outside the transaction. Returns null when there is no usable record for the key (none, or
    /// past its retention); returns Replayed only for the same fingerprint AND proof, otherwise a key conflict.
    /// </summary>
    private async Task<CreateAppointmentOutcome?> ReplayAsync(string key, byte[] fingerprint, Guid proofId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        var existing = await db.IdempotencyRecords.AsNoTracking().SingleOrDefaultAsync(r => r.Key == key, cancellationToken);
        return existing is null ? null : Replay(existing, fingerprint, proofId, clock.GetUtcNow().UtcDateTime);
    }

    /// <summary>
    /// Null when the record is past its retention (no replay is offered); Replayed for the identical request of the
    /// same proof bearer; a key conflict for anything else. Knowing a key never reveals a receipt.
    /// </summary>
    private static CreateAppointmentOutcome? Replay(IdempotencyRecord record, byte[] fingerprint, Guid proofId, DateTime nowUtc)
    {
        if (record.ExpiresAtUtc <= nowUtc)
        {
            return null;
        }

        return record.VerificationProofId == proofId && CryptographicOperations.FixedTimeEquals(record.RequestFingerprint, fingerprint)
            ? new CreateAppointmentOutcome.Replayed(JsonSerializer.Deserialize<AppointmentReceipt>(record.ResponseBody, Json)!)
            : Fail(BookingFailure.IdempotencyKeyConflict);
    }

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
/// Whether online booking may be offered: patient verification and a notification transport are configured AND the
/// persisted booking policy (MVP-012) is present and valid. The configuration checks run first, so without OTP or a
/// transport the database is never touched. Any failure to read the policy (no database, missing table or row,
/// invalid values, connection error) answers false: the capabilities endpoint never crashes and never enables booking
/// by accident.
/// </summary>
internal sealed partial class BookingReadiness(
    IServiceProvider services, IPatientVerification verification, IAppointmentNotificationSender notifications,
    ILogger<BookingReadiness> logger)
{
    public async Task<bool> IsEnabledAsync(CancellationToken cancellationToken)
    {
        if (!verification.IsEnabled || !notifications.IsConfigured)
        {
            return false;
        }

        try
        {
            return (await services.GetRequiredService<BookingPolicyStore>().GetPolicyAsync(cancellationToken)).IsConfigured;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogPolicyUnreadable(logger, ex.GetType().Name);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The booking policy could not be read ({ExceptionType}); online booking is reported as unavailable.")]
    private static partial void LogPolicyUnreadable(ILogger logger, string exceptionType);
}

/// <summary>Configuration section <c>Booking:Appointments</c> (technical settings with safe defaults).</summary>
public sealed class AppointmentOptions
{
    public const string SectionName = "Booking:Appointments";

    /// <summary>
    /// How long an idempotency key and its stored receipt are kept (1–168 hours). Within this window the exact same
    /// request from the same proof bearer is replayed even after the proof expired; nothing new is ever authorized
    /// by an expired proof.
    /// </summary>
    public int IdempotencyRetentionHours { get; set; } = 24;

    /// <summary>POST /api/appointments per client IP per minute (1–600).</summary>
    public int RequestsPerMinutePerClient { get; set; } = 10;
}
