using DentalClinic.Modules.Booking.Contracts;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Booking.Features;

/// <summary>Booking's implementation of <see cref="IBookingIdentitySignalReader"/> (owner-run commands only).</summary>
internal sealed class BookingIdentitySignalReader(BookingDbContext db) : IBookingIdentitySignalReader
{
    public async Task<IReadOnlyList<BookingIdentitySignal>> GetSignalsAsync(CancellationToken cancellationToken)
    {
        var appointments = await db.Appointments.AsNoTracking()
            .Select(a => new { a.Id, a.PatientId, a.Status, a.Source, a.StartAtUtc, a.EndAtUtc })
            .ToListAsync(cancellationToken);
        var reused = (await db.StaffBookings.AsNoTracking()
                .Where(r => r.PatientRegistration == StaffBookingRecord.PatientReused)
                .Select(r => r.AppointmentId)
                .ToListAsync(cancellationToken))
            .ToHashSet();

        return [.. appointments.GroupBy(a => a.PatientId).OrderBy(g => g.Key).Select(group =>
        {
            var open = group.Where(a => a.Status is AppointmentStatus.Confirmed or AppointmentStatus.CheckedIn)
                .OrderBy(a => a.StartAtUtc).ToList();
            var latestEnd = DateTime.MinValue;
            var overlapping = false;
            foreach (var appointment in open)
            {
                overlapping |= appointment.StartAtUtc < latestEnd;
                latestEnd = appointment.EndAtUtc > latestEnd ? appointment.EndAtUtc : latestEnd;
            }

            return new BookingIdentitySignal(
                group.Key, group.Count(), open.Count, overlapping,
                group.Count(a => a.Source == AppointmentSource.Patient), group.Count(a => reused.Contains(a.Id)));
        })];
    }
}
