namespace DentalClinic.Modules.Clinic.Domain;

/// <summary>
/// A date-specific exception to a doctor's weekly schedule, on a clinic-local date.
/// Only <see cref="ScheduleExceptionKind.Closed"/> exists today: either the whole day (no times) or a
/// [start, end) closure period within the day.
/// </summary>
/// <remarks>
/// Explicitly deferred (not assumed): special opening overrides, precedence between holidays/exceptions and
/// weekly hours, overlapping exceptions, and DST transition handling. The <c>kind</c> column and its check
/// constraint are designed so a new kind can be added by a later migration.
/// </remarks>
internal sealed class DoctorScheduleException
{
    public const int ReasonMaxLength = 500;

    private DoctorScheduleException()
    {
    }

    private DoctorScheduleException(Guid doctorId, DateOnly localDate, ScheduleExceptionKind kind, TimeOnly? start, TimeOnly? end, string? reason)
    {
        if (start.HasValue != end.HasValue)
        {
            throw new ArgumentException("Provide both start and end times for a partial closure, or neither for a full day.");
        }

        if (start >= end)
        {
            throw new ArgumentException("Start time must be earlier than end time.", nameof(end));
        }

        if (reason is { Length: > ReasonMaxLength })
        {
            throw new ArgumentException($"Reason cannot exceed {ReasonMaxLength} characters.", nameof(reason));
        }

        Id = Guid.CreateVersion7();
        DoctorId = doctorId;
        LocalDate = localDate;
        Kind = kind;
        StartLocalTime = start;
        EndLocalTime = end;
        Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
    }

    public Guid Id { get; private set; }

    public Guid DoctorId { get; private set; }

    public DateOnly LocalDate { get; private set; }

    public ScheduleExceptionKind Kind { get; private set; }

    /// <summary>Null together with <see cref="EndLocalTime"/> means the whole day.</summary>
    public TimeOnly? StartLocalTime { get; private set; }

    public TimeOnly? EndLocalTime { get; private set; }

    /// <summary>Internal note for staff. Never exposed by public APIs.</summary>
    public string? Reason { get; private set; }

    /// <summary>Optimistic concurrency version for staff edits (MVP-007).</summary>
    public int Version { get; private set; } = 1;

    public bool IsFullDay => StartLocalTime is null;

    /// <summary>Replaces the closure's period and note (same validation as creation).</summary>
    public void Update(DateOnly localDate, TimeOnly? start, TimeOnly? end, string? reason)
    {
        var check = new DoctorScheduleException(DoctorId, localDate, ScheduleExceptionKind.Closed, start, end, reason);
        LocalDate = check.LocalDate;
        StartLocalTime = check.StartLocalTime;
        EndLocalTime = check.EndLocalTime;
        Reason = check.Reason;
        Version++;
    }

    public static DoctorScheduleException FullDayClosure(Guid doctorId, DateOnly localDate, string? reason = null) =>
        new(doctorId, localDate, ScheduleExceptionKind.Closed, null, null, reason);

    public static DoctorScheduleException PartialClosure(Guid doctorId, DateOnly localDate, TimeOnly start, TimeOnly end, string? reason = null) =>
        new(doctorId, localDate, ScheduleExceptionKind.Closed, start, end, reason);
}

/// <summary>Persisted as lowercase text (<c>closed</c>). New kinds require a migration updating the check constraint.</summary>
internal enum ScheduleExceptionKind
{
    Closed = 1,
}
