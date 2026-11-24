using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DentalClinic.Modules.Booking.Availability;

/// <summary>
/// Configuration section <c>Booking:Availability</c>. Every value is an <b>unapproved business policy</b>
/// (docs/PRD.md "Explicitly unresolved product decisions", DEC-008), so none has a built-in default:
/// when any value is missing or out of bounds, availability fails closed (HTTP 503) instead of guessing.
/// <c>appsettings.Development.json</c> carries clearly-labelled provisional values for local development only.
/// </summary>
public sealed class AvailabilityOptions
{
    public const string SectionName = "Booking:Availability";

    public const int MinSlotIncrementMinutes = 5;
    public const int MaxSlotIncrementMinutes = 240;
    public const int MaxLeadTimeMinutes = 7 * 24 * 60;
    public const int MaxDaysAheadLimit = 90;

    /// <summary>IANA time zone of the clinic, e.g. <c>Africa/Cairo</c> (provisional, DEC-008). Never the server's zone.</summary>
    public string? TimeZoneId { get; set; }

    /// <summary>Distance between candidate start times within a permitted working segment (5–240).</summary>
    public int? SlotIncrementMinutes { get; set; }

    /// <summary>Minimum time between now and a slot start (0–10080). Past starts are always excluded.</summary>
    public int? MinimumLeadTimeMinutes { get; set; }

    /// <summary>Last bookable clinic-local date, counted in days from clinic-local today (0–90). Caps workload.</summary>
    public int? MaximumDaysAhead { get; set; }
}

/// <summary>Validated availability policy. Only produced from complete, in-bounds configuration.</summary>
internal sealed record AvailabilityPolicy(
    TimeZoneInfo TimeZone,
    int SlotIncrementMinutes,
    int MinimumLeadTimeMinutes,
    int MaximumDaysAhead);

internal sealed record AvailabilityPolicyResult(AvailabilityPolicy? Policy, IReadOnlyList<string> Errors)
{
    public bool IsConfigured => Policy is not null;
}

/// <summary>Turns <see cref="AvailabilityOptions"/> into an <see cref="AvailabilityPolicy"/> or a list of configuration errors.</summary>
internal sealed partial class AvailabilityPolicyProvider(IOptionsMonitor<AvailabilityOptions> options, ILogger<AvailabilityPolicyProvider> logger)
{
    /// <summary>Whether the current configuration is complete and valid (no logging).</summary>
    public bool IsConfigured => Validate(options.CurrentValue).IsConfigured;

    public AvailabilityPolicyResult Get()
    {
        var result = Validate(options.CurrentValue);
        if (!result.IsConfigured)
        {
            LogNotConfigured(logger, string.Join("; ", result.Errors));
        }

        return result;
    }

    internal static AvailabilityPolicyResult Validate(AvailabilityOptions value)
    {
        var errors = new List<string>();
        var timeZone = ResolveTimeZone(value.TimeZoneId, errors);
        var increment = Bounded(value.SlotIncrementMinutes, nameof(AvailabilityOptions.SlotIncrementMinutes),
            AvailabilityOptions.MinSlotIncrementMinutes, AvailabilityOptions.MaxSlotIncrementMinutes, errors);
        var leadTime = Bounded(value.MinimumLeadTimeMinutes, nameof(AvailabilityOptions.MinimumLeadTimeMinutes),
            0, AvailabilityOptions.MaxLeadTimeMinutes, errors);
        var daysAhead = Bounded(value.MaximumDaysAhead, nameof(AvailabilityOptions.MaximumDaysAhead),
            0, AvailabilityOptions.MaxDaysAheadLimit, errors);

        return errors.Count == 0
            ? new AvailabilityPolicyResult(new AvailabilityPolicy(timeZone!, increment, leadTime, daysAhead), errors)
            : new AvailabilityPolicyResult(null, errors);
    }

    internal static TimeZoneInfo? ResolveTimeZone(string? id, List<string> errors)
    {
        const string key = AvailabilityOptions.SectionName + ":" + nameof(AvailabilityOptions.TimeZoneId);
        if (string.IsNullOrWhiteSpace(id))
        {
            errors.Add($"{key} is not set (IANA time zone required; the server time zone is never assumed).");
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

    private static int Bounded(int? value, string name, int min, int max, List<string> errors)
    {
        var key = $"{AvailabilityOptions.SectionName}:{name}";
        if (value is null)
        {
            errors.Add($"{key} is not set.");
            return 0;
        }

        if (value < min || value > max)
        {
            errors.Add($"{key} must be between {min} and {max}.");
            return 0;
        }

        return value.Value;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Availability is not configured; returning 503. {Errors}")]
    private static partial void LogNotConfigured(ILogger logger, string errors);
}

/// <summary>
/// The configured clinic time zone alone (<c>Booking:Availability:TimeZoneId</c>, IANA), for staff views that need
/// clinic-local dates even when the public booking policy is not complete. Null when missing or invalid.
/// </summary>
internal sealed class ClinicTimeZoneProvider(IOptionsMonitor<AvailabilityOptions> options)
{
    public TimeZoneInfo? Current => AvailabilityPolicyProvider.ResolveTimeZone(options.CurrentValue.TimeZoneId, []);
}
