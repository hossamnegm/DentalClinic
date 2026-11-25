namespace DentalClinic.Modules.Booking.Domain;

/// <summary>
/// Staff-owned manual calendar block (MVP-008, proposed DEC-021): internal metadata for exactly one
/// <see cref="CalendarEntry"/> of kind <see cref="CalendarEntryKind.Block"/>. The interval itself lives on the entry, so
/// the exclusion constraint <c>ex_calendar_entries_doctor_no_overlap</c> is the only overlap arbiter. A block is never
/// an appointment and never touches one. Release is soft: the entry is deactivated and the row keeps its history.
/// </summary>
internal sealed class CalendarBlock
{
    public const int ReasonMaxLength = 500;

    private CalendarBlock()
    {
    }

    public CalendarBlock(
        Guid id, Guid calendarEntryId, Guid doctorId, string reason, string timeZoneId, Guid createdByStaffId,
        string idempotencyKey, byte[] requestFingerprint, DateTime createdAtUtc)
    {
        Id = id;
        CalendarEntryId = calendarEntryId;
        DoctorId = doctorId;
        Reason = reason;
        TimeZoneId = timeZoneId;
        CreatedByStaffId = createdByStaffId;
        IdempotencyKey = idempotencyKey;
        RequestFingerprint = requestFingerprint;
        CreatedAtUtc = createdAtUtc;
        Version = 1;
    }

    public Guid Id { get; private set; }

    /// <summary>Unique: one block per calendar entry (same schema, so a real foreign key).</summary>
    public Guid CalendarEntryId { get; private set; }

    public Guid DoctorId { get; private set; }

    /// <summary>Internal staff note. Admin views only: never in public availability, events or logs.</summary>
    public string Reason { get; private set; } = string.Empty;

    /// <summary>The clinic zone the local start/end were entered in.</summary>
    public string TimeZoneId { get; private set; } = string.Empty;

    public Guid CreatedByStaffId { get; private set; }

    /// <summary>Create Idempotency-Key, unique per staff account; kept with the block (no expiry).</summary>
    public string IdempotencyKey { get; private set; } = string.Empty;

    public byte[] RequestFingerprint { get; private set; } = [];

    public DateTime CreatedAtUtc { get; private set; }

    public DateTime? ReleasedAtUtc { get; private set; }

    public Guid? ReleasedByStaffId { get; private set; }

    public int Version { get; private set; }

    public bool IsReleased => ReleasedAtUtc is not null;

    public void Release(Guid staffId, DateTime nowUtc)
    {
        if (IsReleased)
        {
            throw new InvalidOperationException("Block already released.");
        }

        ReleasedAtUtc = nowUtc;
        ReleasedByStaffId = staffId;
        Version++;
    }
}

/// <summary>Append-only (trigger) staff change history of a block: at most one row per action.</summary>
internal sealed class CalendarBlockHistoryEntry
{
    public const string Created = "created";
    public const string Released = "released";

    private CalendarBlockHistoryEntry()
    {
    }

    public CalendarBlockHistoryEntry(Guid id, Guid blockId, string action, Guid staffAccountId, int versionAfter, DateTime occurredAtUtc)
    {
        Id = id;
        BlockId = blockId;
        Action = action;
        StaffAccountId = staffAccountId;
        VersionAfter = versionAfter;
        OccurredAtUtc = occurredAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid BlockId { get; private set; }

    public string Action { get; private set; } = string.Empty;

    public Guid StaffAccountId { get; private set; }

    public int VersionAfter { get; private set; }

    public DateTime OccurredAtUtc { get; private set; }
}
