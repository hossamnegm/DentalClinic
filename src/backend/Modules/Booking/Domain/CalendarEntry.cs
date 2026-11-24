namespace DentalClinic.Modules.Booking.Domain;

/// <summary>
/// One occupied interval [<see cref="StartAtUtc"/>, <see cref="EndAtUtc"/>) in a doctor's calendar: an
/// appointment's occupation (service duration + buffer) or a manual block. While <see cref="IsActive"/>, the
/// database refuses any other active entry of the same doctor that overlaps it (exclusion constraint
/// <c>ex_calendar_entries_doctor_no_overlap</c>, SQLSTATE 23P01).
/// </summary>
/// <remarks>
/// No public write API creates entries in this slice (MVP-003). Appointment creation arrives with OTP and the
/// transactional booking command; blocks arrive with authenticated admin APIs (DEC-007). Entries are never
/// deleted to release time: they are deactivated, keeping history.
/// </remarks>
internal sealed class CalendarEntry
{
    private CalendarEntry()
    {
    }

    public CalendarEntry(Guid doctorId, CalendarEntryKind kind, DateTime startAtUtc, DateTime endAtUtc, DateTime createdAtUtc)
    {
        if (doctorId == Guid.Empty)
        {
            throw new ArgumentException("Doctor id is required.", nameof(doctorId));
        }

        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown calendar entry kind.");
        }

        RequireUtc(startAtUtc, nameof(startAtUtc));
        RequireUtc(endAtUtc, nameof(endAtUtc));
        RequireUtc(createdAtUtc, nameof(createdAtUtc));
        if (endAtUtc <= startAtUtc)
        {
            throw new ArgumentException("End must be after start.", nameof(endAtUtc));
        }

        Id = Guid.CreateVersion7();
        DoctorId = doctorId;
        Kind = kind;
        StartAtUtc = startAtUtc;
        EndAtUtc = endAtUtc;
        IsActive = true;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    /// <summary>Doctor id owned by the Clinic module. No cross-schema foreign key: modules own their schemas.</summary>
    public Guid DoctorId { get; private set; }

    public CalendarEntryKind Kind { get; private set; }

    public DateTime StartAtUtc { get; private set; }

    /// <summary>Exclusive end. For appointments this includes the service buffer.</summary>
    public DateTime EndAtUtc { get; private set; }

    public bool IsActive { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }

    public DateTime UpdatedAtUtc { get; private set; }

    /// <summary>Releases the interval (for example on cancellation) while keeping the row as history.</summary>
    public void Deactivate(DateTime nowUtc)
    {
        RequireUtc(nowUtc, nameof(nowUtc));
        IsActive = false;
        UpdatedAtUtc = nowUtc;
    }

    /// <summary>Moves the active interval (reschedule). The exclusion constraint re-checks overlaps on UPDATE.</summary>
    public void Move(DateTime startAtUtc, DateTime endAtUtc, DateTime nowUtc)
    {
        RequireUtc(startAtUtc, nameof(startAtUtc));
        RequireUtc(endAtUtc, nameof(endAtUtc));
        RequireUtc(nowUtc, nameof(nowUtc));
        if (!IsActive || endAtUtc <= startAtUtc)
        {
            throw new InvalidOperationException("Only an active entry can move, to a non-empty interval.");
        }

        StartAtUtc = startAtUtc;
        EndAtUtc = endAtUtc;
        UpdatedAtUtc = nowUtc;
    }

    private static void RequireUtc(DateTime value, string parameterName)
    {
        if (value.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException("Calendar instants must be UTC.", parameterName);
        }
    }
}

internal enum CalendarEntryKind
{
    Appointment = 1,
    Block = 2,
}
