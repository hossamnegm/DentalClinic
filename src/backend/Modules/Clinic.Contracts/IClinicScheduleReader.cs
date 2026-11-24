namespace DentalClinic.Modules.Clinic.Contracts;

/// <summary>
/// Read-only view of the Clinic schedule that the Booking module needs to compute availability.
/// Implemented inside the Clinic module (which owns the <c>clinic</c> schema) and resolved through DI,
/// so Booking never touches Clinic tables or <c>ClinicDbContext</c>.
/// </summary>
public interface IClinicScheduleReader
{
    /// <summary>
    /// Returns the bookable configuration of <paramref name="serviceId"/> with <paramref name="doctorId"/> on one
    /// clinic-local date: the doctor's weekly working windows for that weekday and the closures recorded for
    /// that date. All times are clinic-local wall-clock times; converting them to UTC is the caller's job.
    /// </summary>
    Task<ScheduleLookupResult> GetDayScheduleAsync(Guid doctorId, Guid serviceId, DateOnly localDate, CancellationToken cancellationToken);
}

/// <summary>Why a doctor/service pair can or cannot be scheduled.</summary>
public enum ScheduleLookupStatus
{
    /// <summary>Doctor and service are active and the doctor offers the service. <see cref="ScheduleLookupResult.Schedule"/> is set.</summary>
    Found = 0,

    /// <summary>The doctor does not exist or is inactive (inactive doctors are never bookable).</summary>
    DoctorNotFound = 1,

    /// <summary>The service does not exist or is inactive.</summary>
    ServiceNotFound = 2,

    /// <summary>Both are active but the doctor does not offer the service.</summary>
    ServiceNotOfferedByDoctor = 3,
}

public sealed record ScheduleLookupResult(ScheduleLookupStatus Status, DoctorDaySchedule? Schedule)
{
    public static ScheduleLookupResult Failed(ScheduleLookupStatus status) => new(status, null);

    public static ScheduleLookupResult Found(DoctorDaySchedule schedule) => new(ScheduleLookupStatus.Found, schedule);
}

/// <param name="DurationMinutes">Service duration (&gt; 0).</param>
/// <param name="BufferMinutes">Buffer after the service (&gt;= 0); part of the occupied interval.</param>
/// <param name="WorkingWindows">Weekly working windows for the date's weekday, sorted by start, non-overlapping.</param>
/// <param name="ClosedAllDay">True when a full-day closure exists for the date.</param>
/// <param name="Closures">Partial closures for the date, sorted by start (may overlap each other).</param>
public sealed record DoctorDaySchedule(
    Guid DoctorId,
    Guid ServiceId,
    DateOnly LocalDate,
    int DurationMinutes,
    int BufferMinutes,
    IReadOnlyList<LocalTimeWindow> WorkingWindows,
    bool ClosedAllDay,
    IReadOnlyList<LocalTimeWindow> Closures);

/// <summary>Half-open clinic-local wall-clock interval [<see cref="Start"/>, <see cref="End"/>) within one day.</summary>
public readonly record struct LocalTimeWindow(TimeOnly Start, TimeOnly End);
