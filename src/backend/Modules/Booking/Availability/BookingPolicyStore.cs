using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DentalClinic.Modules.Booking.Availability;

/// <summary>Validated availability policy. Only produced from a complete, in-bounds persisted policy row.</summary>
internal sealed record AvailabilityPolicy(
    TimeZoneInfo TimeZone,
    int SlotIncrementMinutes,
    int MinimumLeadTimeMinutes,
    int MaximumDaysAhead);

internal sealed record AvailabilityPolicyResult(AvailabilityPolicy? Policy, IReadOnlyList<string> Errors)
{
    public bool IsConfigured => Policy is not null;
}

/// <summary>
/// The global policy lock protocol (MVP-012, DEC-024): one PostgreSQL transaction-scoped advisory lock,
/// <c>booking:policy</c>.
/// <list type="bullet">
/// <item>Every transaction that VALIDATES a booking command against the policy (patient booking, staff booking,
///   reschedule) takes it in SHARED mode as its <b>first</b> lock, before any other advisory or row lock, and holds it
///   until commit. It reads the policy row only after that (READ COMMITTED: a fresh statement snapshot).</item>
/// <item>The admin policy writer takes it EXCLUSIVELY as its only advisory lock, then locks and updates the policy row
///   and appends the audit entry. It takes no appointment, calendar or schedule lock.</item>
/// </list>
/// Consequences: a policy edit waits for in-flight booking commands to commit (they commit under the policy they
/// validated, which was current) and every later command waits for the edit and then reads the new values: no
/// command can commit after an edit commits having validated older values. A transaction waiting for this lock holds
/// no other lock, and the writer waits for nothing but this lock, so the lock adds no waits-for cycle. Read-only
/// previews (availability, reschedule options, capabilities) do not lock and may briefly show either version.
/// </summary>
internal static class BookingPolicyLock
{
    public const string Key = "booking:policy";

    public static Task AcquireSharedAsync(DatabaseFacade database, CancellationToken cancellationToken) =>
        database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock_shared(hashtextextended({Key}, 0))", cancellationToken);

    public static Task AcquireExclusiveAsync(DatabaseFacade database, CancellationToken cancellationToken) =>
        database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({Key}, 0))", cancellationToken);
}

/// <summary>
/// Reads the persisted clinic booking policy (<c>booking.booking_policy</c>, one row) on the caller's
/// <see cref="BookingDbContext"/>, so inside a transaction the read runs on that transaction's connection. There is
/// no cache and no configuration fallback: every call reads the database, so all app instances sharing a database
/// see an edit immediately. A missing table/row, an unknown or non-IANA zone, or values outside
/// <see cref="BookingPolicyLimits"/> make the policy "not configured" (callers fail closed).
/// </summary>
internal sealed partial class BookingPolicyStore(BookingDbContext db, ILogger<BookingPolicyStore> logger)
{
    /// <summary>
    /// The row, or null when the table or row is missing or the database cannot be reached (fail closed; logged).
    /// Constraint, deadlock and other SQL errors propagate.
    /// </summary>
    public async Task<BookingPolicySettings?> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await db.BookingPolicy.AsNoTracking().SingleOrDefaultAsync(p => p.Id == BookingPolicySettings.SingletonId, cancellationToken);
        }
        catch (Exception ex) when (FindPostgres(ex) is { SqlState: PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.UndefinedColumn })
        {
            LogMissingTable(logger);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && IsUnavailable(ex))
        {
            LogUnreachable(logger, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// "Cannot answer now" persistence failures: no database configured, connection/network failures, server shutdown,
    /// lock or statement timeout, missing table. Constraint/trigger violations and deadlocks are NOT included.
    /// </summary>
    internal static bool IsUnavailable(Exception ex)
    {
        if (FindPostgres(ex) is { } postgres)
        {
            return postgres.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.UndefinedTable
                       or PostgresErrorCodes.UndefinedColumn or PostgresErrorCodes.QueryCanceled
                   || postgres.SqlState.StartsWith("08", StringComparison.Ordinal) || postgres.SqlState.StartsWith("57P", StringComparison.Ordinal);
        }

        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is BuildingBlocks.Persistence.DatabaseNotConfiguredException or NpgsqlException or System.Net.Sockets.SocketException or TimeoutException)
            {
                return true;
            }
        }

        return false;
    }

    public async Task<AvailabilityPolicyResult> GetPolicyAsync(CancellationToken cancellationToken)
    {
        var result = Validate(await ReadAsync(cancellationToken));
        if (!result.IsConfigured)
        {
            LogNotConfigured(logger, string.Join("; ", result.Errors));
        }

        return result;
    }

    /// <summary>The clinic zone alone (admin calendar, blocks, receipts); null when the row is missing or invalid.</summary>
    public async Task<TimeZoneInfo?> GetTimeZoneAsync(CancellationToken cancellationToken)
    {
        var row = await ReadAsync(cancellationToken);
        return row is null ? null : ResolveTimeZone(row.TimeZoneId, []);
    }

    internal static AvailabilityPolicyResult Validate(BookingPolicySettings? row)
    {
        if (row is null)
        {
            return new AvailabilityPolicyResult(null, ["booking.booking_policy has no policy row (apply the Booking migrations)."]);
        }

        var errors = new List<string>();
        var timeZone = ResolveTimeZone(row.TimeZoneId, errors);
        if (!BookingPolicyLimits.SlotIncrementInRange(row.SlotIncrementMinutes))
        {
            errors.Add($"slot_increment_minutes must be between {BookingPolicyLimits.MinSlotIncrementMinutes} and {BookingPolicyLimits.MaxSlotIncrementMinutes}.");
        }

        if (!BookingPolicyLimits.LeadTimeInRange(row.MinimumLeadTimeMinutes))
        {
            errors.Add($"minimum_lead_time_minutes must be between {BookingPolicyLimits.MinLeadTimeMinutes} and {BookingPolicyLimits.MaxLeadTimeMinutes}.");
        }

        if (!BookingPolicyLimits.DaysAheadInRange(row.MaximumDaysAhead))
        {
            errors.Add($"maximum_days_ahead must be between {BookingPolicyLimits.MinDaysAhead} and {BookingPolicyLimits.MaxDaysAhead}.");
        }

        return errors.Count == 0
            ? new AvailabilityPolicyResult(new AvailabilityPolicy(timeZone!, row.SlotIncrementMinutes, row.MinimumLeadTimeMinutes, row.MaximumDaysAhead), errors)
            : new AvailabilityPolicyResult(null, errors);
    }

    internal static TimeZoneInfo? ResolveTimeZone(string? id, List<string> errors)
    {
        const string key = "booking.booking_policy.time_zone_id";
        if (string.IsNullOrWhiteSpace(id))
        {
            errors.Add($"{key} is empty (IANA time zone required; the server time zone is never assumed).");
            return null;
        }

        if (!TimeZoneInfo.TryFindSystemTimeZoneById(id, out var timeZone))
        {
            errors.Add($"{key} '{id}' is not a known time zone on this host.");
            return null;
        }

        // Windows ids such as "Egypt Standard Time" resolve too; require the portable IANA form.
        if (!timeZone.HasIanaId || !string.Equals(timeZone.Id, id, StringComparison.Ordinal))
        {
            errors.Add($"{key} '{id}' must be an IANA time zone id (for example 'Africa/Cairo').");
            return null;
        }

        return timeZone;
    }

    private static PostgresException? FindPostgres(Exception? exception)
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "The booking policy is not configured; booking fails closed. {Errors}")]
    private static partial void LogNotConfigured(ILogger logger, string errors);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The booking policy could not be read ({ExceptionType}); booking fails closed.")]
    private static partial void LogUnreachable(ILogger logger, string exceptionType);

    [LoggerMessage(Level = LogLevel.Error, Message = "booking.booking_policy does not exist (Booking migration BookingSettings not applied); booking fails closed.")]
    private static partial void LogMissingTable(ILogger logger);
}

/// <summary>
/// The superseded configuration section <c>Booking:Availability</c> (MVP-003 … MVP-010). It is NOT read as policy any
/// more; it is bound only so a deployment that still sets it refuses to start (ValidateOnStart) instead of silently
/// ignoring, or being silently overridden by, the database policy. Operator action: compare the old values with
/// <c>GET /api/admin/booking-settings</c>, apply any approved difference through the admin UI, then remove every
/// <c>Booking__Availability__*</c> setting (docs/DECISIONS.md DEC-024, Booking README "Rollout").
/// </summary>
internal sealed class LegacyAvailabilitySettings
{
    public const string SectionName = "Booking:Availability";

    public string? TimeZoneId { get; set; }

    public string? SlotIncrementMinutes { get; set; }

    public string? MinimumLeadTimeMinutes { get; set; }

    public string? MaximumDaysAhead { get; set; }

    public IReadOnlyList<string> PresentKeys() =>
        [.. new[]
            {
                (nameof(TimeZoneId), TimeZoneId),
                (nameof(SlotIncrementMinutes), SlotIncrementMinutes),
                (nameof(MinimumLeadTimeMinutes), MinimumLeadTimeMinutes),
                (nameof(MaximumDaysAhead), MaximumDaysAhead),
            }
            .Where(p => !string.IsNullOrWhiteSpace(p.Item2))
            .Select(p => $"{SectionName}:{p.Item1}")];

    public const string SupersededMessage =
        "Booking:Availability:* (env Booking__Availability__*) is superseded by the database booking policy (booking.booking_policy, " +
        "edited at /admin/booking-settings; DEC-024) and is no longer read. Compare the old values with the database policy, apply any " +
        "approved difference through the admin UI, then remove these settings. The API will not start while they are set.";
}

/// <summary>Refuses startup while any superseded key is set, naming the keys (never their values).</summary>
internal sealed class LegacyAvailabilitySettingsValidator : IValidateOptions<LegacyAvailabilitySettings>
{
    public ValidateOptionsResult Validate(string? name, LegacyAvailabilitySettings options) =>
        options.PresentKeys() is { Count: > 0 } keys
            ? ValidateOptionsResult.Fail($"{LegacyAvailabilitySettings.SupersededMessage} Still set: {string.Join(", ", keys)}.")
            : ValidateOptionsResult.Success;
}
