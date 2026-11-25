using DentalClinic.Modules.Booking.Contracts;
using DentalClinic.Modules.Booking.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Booking.Features;

/// <summary>Booking's implementation of <see cref="IFutureAppointmentReader"/> (read-only, no patient data).</summary>
internal sealed class FutureAppointmentReader(BookingDbContext db) : IFutureAppointmentReader
{
    public async Task<IReadOnlyList<BookedInterval>> GetActiveAsync(
        IReadOnlyCollection<Guid> doctorIds, Guid? serviceId, DateTime afterUtc, CancellationToken cancellationToken)
    {
        if (doctorIds.Count > IFutureAppointmentReader.MaxDoctorsPerCall)
        {
            throw new ArgumentException($"At most {IFutureAppointmentReader.MaxDoctorsPerCall} doctors per call.", nameof(doctorIds));
        }

        if (doctorIds.Count == 0)
        {
            return [];
        }

        // Occupancy, not status, decides: an appointment counts while its calendar entry is active (cancellation
        // deactivates it; check-in, in progress and completed keep it, even for a future start - DEC-019).
        var ids = doctorIds.Distinct().ToArray();
        var query = db.Appointments.AsNoTracking()
            .Join(db.CalendarEntries.AsNoTracking(), a => a.CalendarEntryId, e => e.Id, (a, e) => new { a, e })
            .Where(x => ids.Contains(x.a.DoctorId) && x.e.IsActive && x.a.EndAtUtc > afterUtc);
        if (serviceId is { } service)
        {
            query = query.Where(x => x.a.ServiceId == service);
        }

        return await query
            .OrderBy(x => x.a.StartAtUtc)
            .Select(x => new BookedInterval(
                x.a.Reference, x.a.DoctorId, x.a.ServiceId, x.a.StartAtUtc, x.a.EndAtUtc, x.a.TimeZoneId, x.a.DurationMinutes, x.a.BufferMinutes))
            .ToListAsync(cancellationToken);
    }
}
