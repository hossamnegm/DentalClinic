using DentalClinic.Modules.Booking.Contracts;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Booking.Features;

/// <summary>Booking's implementation of <see cref="IFutureAppointmentReader"/> (read-only, no patient data).</summary>
internal sealed class FutureAppointmentReader(BookingDbContext db) : IFutureAppointmentReader
{
    private static readonly AppointmentStatus[] HoldingTime =
        [AppointmentStatus.Confirmed, AppointmentStatus.CheckedIn, AppointmentStatus.InProgress];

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

        var ids = doctorIds.Distinct().ToArray();
        var query = db.Appointments.AsNoTracking()
            .Where(a => ids.Contains(a.DoctorId) && HoldingTime.Contains(a.Status) && a.EndAtUtc > afterUtc);
        if (serviceId is { } service)
        {
            query = query.Where(a => a.ServiceId == service);
        }

        return await query
            .OrderBy(a => a.StartAtUtc)
            .Select(a => new BookedInterval(a.Reference, a.DoctorId, a.ServiceId, a.StartAtUtc, a.EndAtUtc, a.TimeZoneId))
            .ToListAsync(cancellationToken);
    }
}
