namespace DentalClinic.Modules.Clinic.Domain;

/// <summary>
/// One weekly working interval for a doctor, in clinic-local wall-clock time (DEC-008: timezone resolved
/// from clinic configuration, not stored here). Split shifts are several rows for the same weekday.
/// The interval is [StartLocalTime, EndLocalTime) and must lie within one day (start &lt; end).
/// Overlap for the same doctor and weekday is rejected by a PostgreSQL exclusion constraint.
/// </summary>
internal sealed class DoctorWorkingHours
{
    private DoctorWorkingHours()
    {
    }

    public DoctorWorkingHours(Guid doctorId, DayOfWeek weekday, TimeOnly startLocalTime, TimeOnly endLocalTime)
    {
        if (!Enum.IsDefined(weekday))
        {
            throw new ArgumentOutOfRangeException(nameof(weekday), weekday, "Unknown weekday.");
        }

        if (startLocalTime >= endLocalTime)
        {
            throw new ArgumentException("Start time must be earlier than end time (intervals cannot cross midnight).", nameof(endLocalTime));
        }

        Id = Guid.CreateVersion7();
        DoctorId = doctorId;
        Weekday = weekday;
        StartLocalTime = startLocalTime;
        EndLocalTime = endLocalTime;
    }

    public Guid Id { get; private set; }

    public Guid DoctorId { get; private set; }

    /// <summary>Stored as smallint using .NET <see cref="DayOfWeek"/> numbering (0 = Sunday … 6 = Saturday), same as PostgreSQL <c>extract(dow)</c>.</summary>
    public DayOfWeek Weekday { get; private set; }

    public TimeOnly StartLocalTime { get; private set; }

    public TimeOnly EndLocalTime { get; private set; }

    /// <summary>Optimistic concurrency version for staff edits (MVP-007).</summary>
    public int Version { get; private set; } = 1;

    public void Update(DayOfWeek weekday, TimeOnly startLocalTime, TimeOnly endLocalTime)
    {
        _ = new DoctorWorkingHours(DoctorId, weekday, startLocalTime, endLocalTime); // same validation
        Weekday = weekday;
        StartLocalTime = startLocalTime;
        EndLocalTime = endLocalTime;
        Version++;
    }
}
