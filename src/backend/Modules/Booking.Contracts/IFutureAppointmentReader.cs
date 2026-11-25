namespace DentalClinic.Modules.Booking.Contracts;

/// <summary>
/// Read-only, Booking-owned view of upcoming booked intervals (MVP-007, DEC-020). Used by Clinic schedule writers to
/// refuse changes that would invalidate existing bookings. Callers hold the exclusive <c>ClinicScheduleLock</c> of
/// every queried doctor, so no new booking or reschedule for those doctors can commit while they decide.
/// </summary>
public interface IFutureAppointmentReader
{
    /// <summary>Max doctor ids per call.</summary>
    const int MaxDoctorsPerCall = 500;

    /// <summary>
    /// Appointments of the given doctors (optionally one service) that still OCCUPY calendar time: their calendar entry
    /// is active (every status except cancelled, including completed, which keeps its interval) and the occupied
    /// interval ends after <paramref name="afterUtc"/>.
    /// </summary>
    Task<IReadOnlyList<BookedInterval>> GetActiveAsync(
        IReadOnlyCollection<Guid> doctorIds, Guid? serviceId, DateTime afterUtc, CancellationToken cancellationToken);
}

/// <summary>
/// One booked interval: [StartAtUtc, EndAtUtc) includes the buffer. <see cref="TimeZoneId"/> is the zone the interval
/// was validated in (DEC-019); <see cref="DurationMinutes"/>/<see cref="BufferMinutes"/> are the booked snapshot.
/// No patient data.
/// </summary>
public sealed record BookedInterval(
    string Reference, Guid DoctorId, Guid ServiceId, DateTime StartAtUtc, DateTime EndAtUtc, string TimeZoneId, int DurationMinutes, int BufferMinutes);
