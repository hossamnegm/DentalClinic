using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Features.CreateAppointment;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.Patients.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DentalClinic.Modules.Booking.Features.PatientSelfService;

/// <summary>
/// Owner-approved patient self-service policy (DEC-022). Fixed for MVP-009 on purpose: it is an approved owner decision,
/// not a placeholder, so it is a named constant rather than an optional setting.
/// </summary>
internal static class PatientCancellationPolicy
{
    /// <summary>A patient may cancel a confirmed appointment only while at least this long remains before its UTC start
    /// (exactly six hours before is still allowed).</summary>
    public static readonly TimeSpan MinimumNotice = TimeSpan.FromHours(6);

    public const int MinimumNoticeHours = 6;

    /// <summary>Why the patient cannot cancel now, or null when they can. Always evaluated with the server clock.</summary>
    public static string? Blocker(AppointmentStatus status, DateTime startAtUtc, DateTime nowUtc) => status switch
    {
        AppointmentStatus.Cancelled => "cancelled",
        not AppointmentStatus.Confirmed => "status",
        _ when startAtUtc - nowUtc < MinimumNotice => "notice",
        _ => null,
    };
}

/// <summary>
/// The one verified booking (POST /api/manage-booking/lookup). No patient name or phone, no internal ids, no staff
/// notes and nothing about other bookings. <c>canCancel</c> is decided by the server clock; the deadline is shown for
/// information only.
/// </summary>
public sealed record ManagedBookingDto(
    string Reference,
    string Status,
    int Version,
    string? DoctorName,
    string? ServiceName,
    DateTime StartAtUtc,
    DateTimeOffset StartLocal,
    DateTimeOffset AppointmentEndLocal,
    int DurationMinutes,
    string TimeZone,
    bool CanCancel,
    string? CancelBlockedReason,
    DateTimeOffset CancellationDeadlineLocal,
    int MinimumNoticeHours);

/// <summary>Committed patient cancellation (also the idempotent replay body). Ids and times only.</summary>
public sealed record PatientCancellationResult(
    string Reference,
    string Status,
    int Version,
    DateTime StartAtUtc,
    DateTimeOffset StartLocal,
    DateTimeOffset AppointmentEndLocal,
    string TimeZone,
    DateTime CancelledAtUtc);

internal sealed record PatientCancelCommand(string Reference, string ManagementToken, string IdempotencyKey, int ExpectedVersion);

internal enum PatientFailure
{
    Unavailable,
    VerificationRequired,
    NotFound,
    IdempotencyKeyConflict,
    VersionMismatch,
    AlreadyCancelled,
    NotCancellable,
    NoticePeriodPassed,
    TemporarilyUnavailable,
}

internal abstract record PatientOutcome<T>
{
    public sealed record Succeeded(T Value, bool Replayed) : PatientOutcome<T>;

    public sealed record Failed(PatientFailure Failure) : PatientOutcome<T>;
}

/// <summary>Test seam: runs inside each cancellation attempt after every write was flushed and before COMMIT.</summary>
internal interface IPatientCancellationObserver
{
    Task BeforeCommitAsync(int attempt, CancellationToken cancellationToken);
}

internal sealed class NoOpPatientCancellationObserver : IPatientCancellationObserver
{
    public Task BeforeCommitAsync(int attempt, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Patient self-service (MVP-009, DEC-022): lookup of ONE booking and its cancellation, authorized only by a Patients
/// management proof bound to the same booking reference, whose phone holds a grant (EDHR-002B) for the booking's
/// immutable record. Unknown reference, another record's booking and a phone without a grant all answer the same 404.
/// <para>Cancellation is ONE transaction per attempt, in the staff commands' lock order: advisory lock on
/// (record, Idempotency-Key) → replay check → grant row <c>FOR SHARE</c> → appointment row <c>FOR UPDATE</c> → its calendar entry <c>FOR UPDATE</c>;
/// then, with a FRESH clock, the version, status and six-hour rule; then appointment + calendar entry + history (actor
/// patient) + outbox event + idempotency record are written and committed together, or nothing is. 40P01 retries the
/// whole attempt (bounded).</para>
/// </summary>
internal sealed partial class PatientBookingHandler(
    IServiceScopeFactory scopes,
    IPatientManagementVerification verification,
    IPatientCancellationObserver observer,
    IOptions<AppointmentOptions> options,
    TimeProvider clock,
    ILogger<PatientBookingHandler> logger)
{
    internal const int MaxAttempts = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public bool IsEnabled => verification.IsEnabled;

    public async Task<PatientOutcome<ManagedBookingDto>> LookupAsync(string reference, string token, CancellationToken cancellationToken)
    {
        if (!verification.IsEnabled)
        {
            return new PatientOutcome<ManagedBookingDto>.Failed(PatientFailure.Unavailable);
        }

        var proof = await verification.ResolveAsync(token, reference, includeExpired: false, cancellationToken);
        if (proof is null)
        {
            return new PatientOutcome<ManagedBookingDto>.Failed(PatientFailure.VerificationRequired);
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        var appointment = await db.Appointments.AsNoTracking().SingleOrDefaultAsync(a => a.Reference == reference, cancellationToken);
        // EDHR-002B: the grant for the IMMUTABLE booking record decides. Unknown reference and "not yours" answer alike.
        if (appointment is null
            || !await scope.ServiceProvider.GetRequiredService<IPatientChannelAuthority>()
                .MayManageAsync(proof.ProofId, appointment.PatientId, transaction: null, cancellationToken))
        {
            return new PatientOutcome<ManagedBookingDto>.Failed(PatientFailure.NotFound);
        }

        var labels = await scope.ServiceProvider.GetRequiredService<IClinicDirectory>()
            .GetLabelsAsync([appointment.DoctorId], [appointment.ServiceId], cancellationToken);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(appointment.TimeZoneId);
        var blocker = PatientCancellationPolicy.Blocker(appointment.Status, appointment.StartAtUtc, clock.GetUtcNow().UtcDateTime);
        return new PatientOutcome<ManagedBookingDto>.Succeeded(new ManagedBookingDto(
            appointment.Reference,
            AppointmentTransitions.ToApi(appointment.Status),
            appointment.Version,
            labels.DoctorNames.GetValueOrDefault(appointment.DoctorId),
            labels.ServiceNames.GetValueOrDefault(appointment.ServiceId),
            appointment.StartAtUtc,
            Local(appointment.StartAtUtc, zone),
            Local(appointment.StartAtUtc.AddMinutes(appointment.DurationMinutes), zone),
            appointment.DurationMinutes,
            zone.Id,
            blocker is null,
            blocker,
            Local(appointment.StartAtUtc - PatientCancellationPolicy.MinimumNotice, zone),
            PatientCancellationPolicy.MinimumNoticeHours), Replayed: false);
    }

    public async Task<PatientOutcome<PatientCancellationResult>> CancelAsync(PatientCancelCommand command, CancellationToken cancellationToken)
    {
        if (!verification.IsEnabled)
        {
            return Fail(PatientFailure.Unavailable);
        }

        // Authentic and bound to this reference; an expired proof may only replay a committed result (checked below).
        var proof = await verification.ResolveAsync(command.ManagementToken, command.Reference, includeExpired: true, cancellationToken);
        if (proof is null)
        {
            return Fail(PatientFailure.VerificationRequired);
        }

        // The booking record comes from the appointment of the proof-bound reference (patient_id is immutable). Receipts
        // stay keyed by (record, key), so receipts written before EDHR-002B remain reachable.
        Guid? bookingPatient;
        await using (var scope = scopes.CreateAsyncScope())
        {
            bookingPatient = await scope.ServiceProvider.GetRequiredService<BookingDbContext>().Appointments.AsNoTracking()
                .Where(a => a.Reference == command.Reference)
                .Select(a => (Guid?)a.PatientId)
                .SingleOrDefaultAsync(cancellationToken);
        }

        if (bookingPatient is not { } patientId)
        {
            return Fail(proof.IsExpired(clock.GetUtcNow().UtcDateTime) ? PatientFailure.VerificationRequired : PatientFailure.NotFound);
        }

        var fingerprint = Fingerprint(command);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await CommitAsync(command, proof, patientId, fingerprint, attempt, cancellationToken);
            }
            catch (Exception ex) when (CreateAppointmentHandler.FindPostgres(ex) is { SqlState: PostgresErrorCodes.DeadlockDetected })
            {
                LogDeadlock(logger, attempt);
                if (attempt >= MaxAttempts)
                {
                    return Fail(PatientFailure.TemporarilyUnavailable);
                }

                await Task.Delay(CreateAppointmentHandler.Backoff(attempt), cancellationToken);
            }
        }
    }

    private async Task<PatientOutcome<PatientCancellationResult>> CommitAsync(
        PatientCancelCommand command, ManagementProof proof, Guid patientId, byte[] fingerprint, int attempt, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // 1. Same patient + key serialized until commit; the loser of a twin race replays.
        await db.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({"patient-op:" + patientId.ToString("N") + ":" + command.IdempotencyKey}, 0))",
            cancellationToken);
        var replayNow = clock.GetUtcNow().UtcDateTime;
        var existing = await db.PatientOperations.AsNoTracking()
            .SingleOrDefaultAsync(o => o.PatientId == patientId && o.Key == command.IdempotencyKey, cancellationToken);
        var authority = scope.ServiceProvider.GetRequiredService<IPatientChannelAuthority>();
        // A receipt is considered ONLY for the proof that committed it (even expired or since revoked), or for a proof
        // that may act on this record now (grant dated before the proof and still active; share-locked). Otherwise it is
        // ignored entirely, so neither the key nor a changed fingerprint reveals that it exists.
        if (existing is not null
            && (existing.ManagementProofId == proof.ProofId
                || await authority.MayManageAsync(proof.ProofId, patientId, transaction.GetDbTransaction(), cancellationToken)))
        {
            return existing.ExpiresAtUtc > replayNow && CryptographicOperations.FixedTimeEquals(existing.RequestFingerprint, fingerprint)
                ? new PatientOutcome<PatientCancellationResult>.Succeeded(
                    JsonSerializer.Deserialize<PatientCancellationResult>(existing.ResponseBody, Json)!, Replayed: true)
                : Fail(PatientFailure.IdempotencyKeyConflict);
        }

        if (proof.IsExpired(replayNow))
        {
            return Fail(PatientFailure.VerificationRequired); // nothing new is authorized by an expired proof
        }

        // 2. Locks: the grant (shared; a revocation waits for this commit), then the appointment, then its calendar
        //    entry (same order as staff commands).
        if (!await authority.MayManageAsync(proof.ProofId, patientId, transaction.GetDbTransaction(), cancellationToken))
        {
            return Fail(PatientFailure.NotFound);
        }


        var appointment = await db.Appointments
            .FromSql($"SELECT * FROM booking.appointments WHERE reference = {command.Reference} AND patient_id = {patientId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (appointment is null)
        {
            return Fail(PatientFailure.NotFound);
        }

        var entry = await db.CalendarEntries
            .FromSql($"SELECT * FROM booking.calendar_entries WHERE id = {appointment.CalendarEntryId} FOR UPDATE")
            .SingleAsync(cancellationToken);

        // 3. Fresh clock under the locks: proof lifetime and the six-hour rule.
        var now = clock.GetUtcNow().UtcDateTime;
        if (proof.IsExpired(now))
        {
            return Fail(PatientFailure.VerificationRequired);
        }

        if (appointment.Version != command.ExpectedVersion)
        {
            return Fail(PatientFailure.VersionMismatch);
        }

        switch (PatientCancellationPolicy.Blocker(appointment.Status, appointment.StartAtUtc, now))
        {
            case "cancelled": return Fail(PatientFailure.AlreadyCancelled);
            case "status": return Fail(PatientFailure.NotCancellable);
            case "notice": return Fail(PatientFailure.NoticePeriodPassed);
        }

        var fromStatus = appointment.Status;
        appointment.ChangeStatus(AppointmentStatus.Cancelled, now);
        entry.Deactivate(now); // frees the interval only if this whole transaction commits

        // 4. History (actor patient) + outbox event (no PII, not dispatched) + idempotency record, same transaction.
        var zone = TimeZoneInfo.FindSystemTimeZoneById(appointment.TimeZoneId);
        var operationId = Guid.CreateVersion7();
        var historyId = Guid.CreateVersion7();
        var messageId = Guid.CreateVersion7();
        var result = new PatientCancellationResult(
            appointment.Reference,
            AppointmentTransitions.ToApi(appointment.Status),
            appointment.Version,
            appointment.StartAtUtc,
            Local(appointment.StartAtUtc, zone),
            Local(appointment.StartAtUtc.AddMinutes(appointment.DurationMinutes), zone),
            zone.Id,
            now);

        db.AppointmentHistory.Add(AppointmentHistoryEntry.PatientCancelled(
            historyId, appointment.Id, operationId, patientId, fromStatus, appointment.StartAtUtc, appointment.EndAtUtc,
            appointment.Version, now, appointment.TimeZoneId));
        db.OutboxMessages.Add(new OutboxMessage(
            messageId,
            LifecycleEvents.CancelledType,
            $"appointment_change:{historyId}",
            JsonSerializer.Serialize(new AppointmentChangedEvent(
                messageId, appointment.Id, appointment.Reference, appointment.PatientId, appointment.DoctorId, appointment.ServiceId,
                BookingDbContext.ActionToDatabase(AppointmentAction.Cancelled), AppointmentTransitions.ToApi(fromStatus),
                AppointmentTransitions.ToApi(appointment.Status), appointment.StartAtUtc, appointment.StartAtUtc, zone.Id, now,
                BookingDbContext.ActorToDatabase(HistoryActor.Patient)), Json),
            now));
        db.PatientOperations.Add(new PatientOperationRecord(
            operationId, patientId, command.IdempotencyKey, appointment.Id, proof.ProofId, fingerprint,
            JsonSerializer.Serialize(result, Json), now, now.AddHours(options.Value.IdempotencyRetentionHours)));

        await db.SaveChangesAsync(cancellationToken);
        await observer.BeforeCommitAsync(attempt, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        LogCancelled(logger, appointment.Id, appointment.Version);
        return new PatientOutcome<PatientCancellationResult>.Succeeded(result, Replayed: false);
    }

    internal static byte[] Fingerprint(PatientCancelCommand c) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|',
            "v1", "patient_cancel", c.Reference, c.ExpectedVersion.ToString(CultureInfo.InvariantCulture))));

    private static DateTimeOffset Local(DateTime utc, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(new DateTimeOffset(utc, TimeSpan.Zero), zone);

    private static PatientOutcome<PatientCancellationResult>.Failed Fail(PatientFailure failure) => new(failure);

    [LoggerMessage(Level = LogLevel.Information, Message = "Appointment {AppointmentId} cancelled by the patient (version {Version}).")]
    private static partial void LogCancelled(ILogger logger, Guid appointmentId, int version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Patient cancellation transaction deadlocked (attempt {Attempt}); retrying the whole transaction.")]
    private static partial void LogDeadlock(ILogger logger, int attempt);
}
