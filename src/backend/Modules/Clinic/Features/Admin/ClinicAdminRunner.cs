using System.Security.Cryptography;
using System.Text.Json;
using DentalClinic.Modules.Booking.Contracts;
using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.Clinic.Domain;
using DentalClinic.Modules.Clinic.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using DentalClinic.Modules.IdentityAccess.Contracts;
using Microsoft.EntityFrameworkCore.Storage;

namespace DentalClinic.Modules.Clinic.Features.Admin;

internal enum ClinicFailure
{
    DoctorNotFound,
    ServiceNotFound,
    WorkingHoursNotFound,
    ClosureNotFound,
    VersionMismatch,
    WorkingHoursOverlap,
    ClosureOverlap,
    ChangeAffectsBookings,
    IdempotencyKeyConflict,
    TemporarilyUnavailable,
}

internal abstract record ClinicOutcome
{
    public sealed record Ok(int Status, object? Body, bool Replayed = false) : ClinicOutcome;

    public sealed record Failed(ClinicFailure Failure, IReadOnlyList<BookedInterval>? Affected = null) : ClinicOutcome;

    /// <summary>EDHR-002A: the session/account no longer grants clinic.configure (revalidated in the transaction).</summary>
    public sealed record Forbidden : ClinicOutcome;
}

/// <summary>Test seam: runs inside each attempt after the changes are staged, just before they are saved and committed.</summary>
internal interface IClinicAdminObserver
{
    Task BeforeCommitAsync(string operation, CancellationToken cancellationToken);
}

internal sealed class NoOpClinicAdminObserver : IClinicAdminObserver
{
    public Task BeforeCommitAsync(string operation, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class ClinicAdminOptions
{
    public const string SectionName = "Clinic:AdminOperations";

    /// <summary>How long a staff Idempotency-Key is remembered (1–168 h). Technical setting, not clinic policy.</summary>
    public int IdempotencyRetentionHours { get; set; } = 24;
}

/// <summary>What one attempt of a command can use: the transaction's DbContext, ordered locks, impact checks, audit.</summary>
internal sealed class ClinicCommandContext(ClinicDbContext db, IFutureAppointmentReader appointments, Guid staffAccountId, DateTime nowUtc)
{
    private readonly HashSet<Guid> lockedDoctors = [];
    private string? lastLocked;

    public ClinicDbContext Db => db;

    public DateTime NowUtc => nowUtc;

    /// <summary>
    /// Exclusive, transaction-scoped <see cref="ClinicScheduleLock"/> for each doctor, taken in ascending GUID order
    /// (PostgreSQL uuid order = canonical text order). Booking and reschedule hold the SHARED lock while validating and
    /// writing, so after this returns no booking for these doctors can be in flight or start until commit. A command
    /// calls this once with its complete doctor set; a second call may only add doctors that sort after those held.
    /// </summary>
    public async Task LockDoctorsAsync(IEnumerable<Guid> doctorIds, CancellationToken cancellationToken)
    {
        foreach (var id in doctorIds.Distinct().Where(id => !lockedDoctors.Contains(id)).OrderBy(id => id.ToString("D"), StringComparer.Ordinal))
        {
            var text = id.ToString("D");
            if (lastLocked is not null && string.CompareOrdinal(text, lastLocked) < 0)
            {
                throw new InvalidOperationException("Schedule locks must be acquired in ascending order.");
            }

            await db.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({ClinicScheduleLock.KeyFor(id)}, 0))", cancellationToken);
            lockedDoctors.Add(id);
            lastLocked = text;
        }
    }

    /// <summary>
    /// Row lock on a service. Every writer of a service row or of its doctor links takes it FIRST, so the set of
    /// doctors offering the service cannot change between reading it and locking those doctors (no TOCTOU).
    /// Lock order everywhere: service row → doctor schedule locks (ascending) → doctor/schedule rows.
    /// </summary>
    public Task<Service?> LockServiceAsync(Guid serviceId, CancellationToken cancellationToken) =>
        db.Services.FromSql($"SELECT * FROM clinic.services WHERE id = {serviceId} FOR UPDATE").SingleOrDefaultAsync(cancellationToken);

    /// <summary>Upcoming booked intervals of locked doctors (Booking contract; separate connection, committed data).</summary>
    public Task<IReadOnlyList<BookedInterval>> BookedAsync(IReadOnlyCollection<Guid> doctorIds, Guid? serviceId, CancellationToken cancellationToken)
    {
        if (doctorIds.Any(id => !lockedDoctors.Contains(id)))
        {
            throw new InvalidOperationException("Impact checks require the doctors' schedule locks.");
        }

        return appointments.GetActiveAsync(doctorIds, serviceId, nowUtc, cancellationToken);
    }

    public void Audit(string entityType, Guid entityId, Guid? doctorId, string change, int? versionAfter) =>
        db.ConfigurationAudit.Add(new ConfigurationAuditEntry(staffAccountId, entityType, entityId, doctorId, change, versionAfter, nowUtc));
}

/// <summary>
/// Runs one staff configuration command (MVP-007, DEC-020): current access revalidated first (EDHR-002A: account row
/// share-locked until commit, before any business lock; replays too), optional idempotency, the command body (which takes its
/// locks through <see cref="ClinicCommandContext"/>), the audit rows and the change in ONE transaction. 23P01 on the
/// working-hours exclusion constraint → overlap; 40P01 → the whole transaction is retried (bounded); anything else
/// rolls back and propagates (500 without details).
/// </summary>
internal sealed partial class ClinicAdminRunner(
    IServiceScopeFactory scopes,
    IClinicAdminObserver observer,
    IOptions<ClinicAdminOptions> options,
    TimeProvider clock,
    ILogger<ClinicAdminRunner> logger)
{
    internal const int MaxAttempts = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<ClinicOutcome> RunAsync(
        string operation, Guid staffAccountId, Guid sessionId, string? idempotencyKey, byte[]? fingerprint,
        Func<ClinicCommandContext, CancellationToken, Task<ClinicOutcome>> body, CancellationToken cancellationToken)
    {
        return await RetryAsync(
            attempt => AttemptAsync(operation, staffAccountId, sessionId, idempotencyKey, fingerprint, body, cancellationToken),
            delay => Task.Delay(delay, cancellationToken),
            number => LogDeadlock(logger, operation, number));
    }

    /// <summary>Bounded whole-transaction retry on deadlock; exclusion violations map to a stable conflict.</summary>
    internal static async Task<ClinicOutcome> RetryAsync(Func<int, Task<ClinicOutcome>> attempt, Func<TimeSpan, Task> delay, Action<int>? onDeadlock = null)
    {
        for (var number = 1; ; number++)
        {
            try
            {
                return await attempt(number);
            }
            catch (Exception ex) when (FindPostgres(ex) is { SqlState: PostgresErrorCodes.ExclusionViolation, ConstraintName: "ex_doctor_working_hours_no_overlap" })
            {
                return new ClinicOutcome.Failed(ClinicFailure.WorkingHoursOverlap);
            }
            catch (Exception ex) when (FindPostgres(ex) is { SqlState: PostgresErrorCodes.DeadlockDetected })
            {
                onDeadlock?.Invoke(number);
                if (number >= MaxAttempts)
                {
                    return new ClinicOutcome.Failed(ClinicFailure.TemporarilyUnavailable);
                }

                await delay(TimeSpan.FromMilliseconds((25 << (number - 1)) + RandomNumberGenerator.GetInt32(0, 25)));
            }
        }
    }

    private async Task<ClinicOutcome> AttemptAsync(
        string operation, Guid staffAccountId, Guid sessionId, string? idempotencyKey, byte[]? fingerprint,
        Func<ClinicCommandContext, CancellationToken, Task<ClinicOutcome>> body, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
        var appointments = scope.ServiceProvider.GetRequiredService<IFutureAppointmentReader>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var access = await scope.ServiceProvider.GetRequiredService<IStaffAccessGuard>()
            .RevalidateAsync(staffAccountId, sessionId, transaction.GetDbTransaction(), cancellationToken);
        if (access?.Has(StaffPermissions.ClinicConfigure) != true)
        {
            return new ClinicOutcome.Forbidden();
        }

        var now = clock.GetUtcNow().UtcDateTime;

        if (idempotencyKey is not null)
        {
            // Twins with the same (staff, key) are serialized; the second one replays the first one's result.
            await db.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({"clinic-admin-op:" + staffAccountId.ToString("N") + ":" + idempotencyKey}, 0))",
                cancellationToken);
            var existing = await db.AdminOperations.AsNoTracking()
                .SingleOrDefaultAsync(o => o.StaffAccountId == staffAccountId && o.Key == idempotencyKey, cancellationToken);
            if (existing is not null)
            {
                return existing.ExpiresAtUtc > now && CryptographicOperations.FixedTimeEquals(existing.RequestFingerprint, fingerprint)
                    ? new ClinicOutcome.Ok(existing.ResponseStatus, JsonDocument.Parse(existing.ResponseBody).RootElement.Clone(), Replayed: true)
                    : new ClinicOutcome.Failed(ClinicFailure.IdempotencyKeyConflict);
            }
        }

        var context = new ClinicCommandContext(db, appointments, staffAccountId, now);
        var outcome = await body(context, cancellationToken);
        if (outcome is not ClinicOutcome.Ok ok)
        {
            return outcome; // nothing saved: the transaction is rolled back on dispose
        }

        if (idempotencyKey is not null)
        {
            // Bounded retention without a worker: this staff member's expired records go with their next create.
            await db.AdminOperations.Where(o => o.StaffAccountId == staffAccountId && o.ExpiresAtUtc <= now).ExecuteDeleteAsync(cancellationToken);
            db.AdminOperations.Add(new ClinicAdminOperation(
                staffAccountId, idempotencyKey, fingerprint!, ok.Status, JsonSerializer.Serialize(ok.Body, Json), now,
                now.AddHours(options.Value.IdempotencyRetentionHours)));
        }

        await observer.BeforeCommitAsync(operation, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        LogChanged(logger, operation);
        return ok;
    }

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

    [LoggerMessage(Level = LogLevel.Information, Message = "Clinic configuration changed by staff: {Operation}.")]
    private static partial void LogChanged(ILogger logger, string operation);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Clinic configuration transaction {Operation} deadlocked (attempt {Attempt}); retrying.")]
    private static partial void LogDeadlock(ILogger logger, string operation, int attempt);
}

/// <summary>
/// Whether an existing booked interval fits a doctor's schedule: inside ONE working window of its clinic-local weekday
/// and not overlapping a closure of that date. Local times use the zone the booking was validated in (DEC-019), so
/// DST shifts are applied per date. Used to refuse changes that would turn a fitting booking into a non-fitting one.
/// </summary>
internal static class ScheduleImpact
{
    internal sealed record Window(DayOfWeek Weekday, TimeOnly Start, TimeOnly End);

    internal sealed record Closure(DateOnly Date, TimeOnly? Start, TimeOnly? End);

    public static bool Fits(BookedInterval booking, IEnumerable<Window> windows, IEnumerable<Closure> closures)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(booking.TimeZoneId);
        var start = TimeZoneInfo.ConvertTimeFromUtc(booking.StartAtUtc, zone);
        var end = TimeZoneInfo.ConvertTimeFromUtc(booking.EndAtUtc, zone);
        if (end.Date != start.Date)
        {
            return false; // working windows never cross midnight
        }

        var date = DateOnly.FromDateTime(start);
        var (s, e) = (TimeOnly.FromDateTime(start), TimeOnly.FromDateTime(end));
        return windows.Any(w => w.Weekday == date.DayOfWeek && w.Start <= s && e <= w.End)
               && !closures.Any(c => c.Date == date && (c.Start is null || (c.Start < e && s < c.End)));
    }

    /// <summary>Bookings that fit before the change and would not fit after it.</summary>
    public static List<BookedInterval> Broken(
        IEnumerable<BookedInterval> bookings,
        IReadOnlyList<Window> windowsBefore, IReadOnlyList<Closure> closuresBefore,
        IReadOnlyList<Window> windowsAfter, IReadOnlyList<Closure> closuresAfter) =>
        [.. bookings.Where(b => Fits(b, windowsBefore, closuresBefore) && !Fits(b, windowsAfter, closuresAfter))];
}
