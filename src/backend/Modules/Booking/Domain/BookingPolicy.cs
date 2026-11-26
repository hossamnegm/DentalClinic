namespace DentalClinic.Modules.Booking.Domain;

/// <summary>
/// Technical bounds of the clinic booking policy (MVP-012, DEC-024). The same numbers are enforced by the admin API,
/// by DB CHECK constraints on <c>booking.booking_policy</c> / <c>booking.booking_policy_history</c> and by the
/// runtime validation of the persisted row (a row outside them makes availability fail closed).
/// </summary>
internal static class BookingPolicyLimits
{
    public const int MinSlotIncrementMinutes = 5;
    public const int MaxSlotIncrementMinutes = 240;
    public const int MinLeadTimeMinutes = 0;
    public const int MaxLeadTimeMinutes = 7 * 24 * 60;
    public const int MinDaysAhead = 0;
    public const int MaxDaysAhead = 90;

    /// <summary>Owner-approved baseline written once by migration <c>BookingSettings</c>.</summary>
    public const string BaselineTimeZoneId = "Africa/Cairo";
    public const int BaselineSlotIncrementMinutes = 15;
    public const int BaselineMinimumLeadTimeMinutes = 60;
    public const int BaselineMaximumDaysAhead = 30;

    public static bool SlotIncrementInRange(int value) => value is >= MinSlotIncrementMinutes and <= MaxSlotIncrementMinutes;

    public static bool LeadTimeInRange(int value) => value is >= MinLeadTimeMinutes and <= MaxLeadTimeMinutes;

    public static bool DaysAheadInRange(int value) => value is >= MinDaysAhead and <= MaxDaysAhead;
}

/// <summary>
/// The single authoritative clinic booking policy (one row, id 1, Booking-owned). The time zone is read-only in the
/// product (no API edits it); the three integers are edited by <c>clinic_admin</c> through
/// <c>PUT /api/admin/booking-settings</c>. Every committed edit bumps <see cref="Version"/> by exactly one and is
/// written together with one <see cref="BookingPolicyHistoryEntry"/> (DB triggers enforce both).
/// </summary>
internal sealed class BookingPolicySettings
{
    public const short SingletonId = 1;

    private BookingPolicySettings()
    {
    }

    /// <summary>Reconstitutes a row (validation tests and diagnostics); persisted rows come from EF.</summary>
    internal BookingPolicySettings(
        string timeZoneId, int slotIncrementMinutes, int minimumLeadTimeMinutes, int maximumDaysAhead, int version, DateTime updatedAtUtc, Guid? updatedByStaffId)
    {
        Id = SingletonId;
        TimeZoneId = timeZoneId;
        SlotIncrementMinutes = slotIncrementMinutes;
        MinimumLeadTimeMinutes = minimumLeadTimeMinutes;
        MaximumDaysAhead = maximumDaysAhead;
        Version = version;
        UpdatedAtUtc = updatedAtUtc;
        UpdatedByStaffId = updatedByStaffId;
    }

    public short Id { get; private set; }

    /// <summary>IANA id. Validated on every read; an unknown or non-IANA id makes availability fail closed.</summary>
    public string TimeZoneId { get; private set; } = string.Empty;

    public int SlotIncrementMinutes { get; private set; }

    public int MinimumLeadTimeMinutes { get; private set; }

    public int MaximumDaysAhead { get; private set; }

    /// <summary>1 for the migration baseline; +1 per committed edit.</summary>
    public int Version { get; private set; }

    public DateTime UpdatedAtUtc { get; private set; }

    /// <summary>Null only for the migration baseline (version 1); otherwise the authenticated staff account.</summary>
    public Guid? UpdatedByStaffId { get; private set; }

    public bool Matches(int slotIncrementMinutes, int minimumLeadTimeMinutes, int maximumDaysAhead) =>
        SlotIncrementMinutes == slotIncrementMinutes && MinimumLeadTimeMinutes == minimumLeadTimeMinutes && MaximumDaysAhead == maximumDaysAhead;

    /// <summary>Applies an edit and returns its audit entry. The caller holds the exclusive policy lock and the row lock.</summary>
    public BookingPolicyHistoryEntry Change(int slotIncrementMinutes, int minimumLeadTimeMinutes, int maximumDaysAhead, Guid staffAccountId, DateTime nowUtc)
    {
        var entry = new BookingPolicyHistoryEntry(
            Guid.CreateVersion7(), Version, Version + 1, staffAccountId, nowUtc, TimeZoneId,
            SlotIncrementMinutes, slotIncrementMinutes,
            MinimumLeadTimeMinutes, minimumLeadTimeMinutes,
            MaximumDaysAhead, maximumDaysAhead);
        SlotIncrementMinutes = slotIncrementMinutes;
        MinimumLeadTimeMinutes = minimumLeadTimeMinutes;
        MaximumDaysAhead = maximumDaysAhead;
        Version++;
        UpdatedAtUtc = nowUtc;
        UpdatedByStaffId = staffAccountId;
        return entry;
    }
}

/// <summary>
/// Append-only audit of one committed policy edit: actor (server-derived staff account), UTC time, old and new values
/// and versions. Holds no patient, OTP or token data.
/// </summary>
internal sealed class BookingPolicyHistoryEntry
{
    private BookingPolicyHistoryEntry()
    {
    }

    public BookingPolicyHistoryEntry(
        Guid id, int fromVersion, int toVersion, Guid changedByStaffId, DateTime changedAtUtc, string timeZoneId,
        int fromSlotIncrementMinutes, int toSlotIncrementMinutes,
        int fromMinimumLeadTimeMinutes, int toMinimumLeadTimeMinutes,
        int fromMaximumDaysAhead, int toMaximumDaysAhead)
    {
        Id = id;
        FromVersion = fromVersion;
        ToVersion = toVersion;
        ChangedByStaffId = changedByStaffId;
        ChangedAtUtc = changedAtUtc;
        TimeZoneId = timeZoneId;
        FromSlotIncrementMinutes = fromSlotIncrementMinutes;
        ToSlotIncrementMinutes = toSlotIncrementMinutes;
        FromMinimumLeadTimeMinutes = fromMinimumLeadTimeMinutes;
        ToMinimumLeadTimeMinutes = toMinimumLeadTimeMinutes;
        FromMaximumDaysAhead = fromMaximumDaysAhead;
        ToMaximumDaysAhead = toMaximumDaysAhead;
    }

    public Guid Id { get; private set; }

    public int FromVersion { get; private set; }

    public int ToVersion { get; private set; }

    public Guid ChangedByStaffId { get; private set; }

    public DateTime ChangedAtUtc { get; private set; }

    /// <summary>The (read-only) zone the edited values applied to, for context.</summary>
    public string TimeZoneId { get; private set; } = string.Empty;

    public int FromSlotIncrementMinutes { get; private set; }

    public int ToSlotIncrementMinutes { get; private set; }

    public int FromMinimumLeadTimeMinutes { get; private set; }

    public int ToMinimumLeadTimeMinutes { get; private set; }

    public int FromMaximumDaysAhead { get; private set; }

    public int ToMaximumDaysAhead { get; private set; }
}
