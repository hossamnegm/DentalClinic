using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.Clinic.Domain;
using DentalClinic.Modules.Clinic.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Clinic.Features.Schedules;

/// <summary>
/// Clinic's implementation of <see cref="IClinicScheduleReader"/>. The only way other modules read Clinic
/// schedule data. Read-only, no tracking.
/// </summary>
internal sealed class ClinicScheduleReader(ClinicDbContext db) : IClinicScheduleReader
{
    public async Task<ScheduleLookupResult> GetDayScheduleAsync(
        Guid doctorId, Guid serviceId, DateOnly localDate, CancellationToken cancellationToken)
    {
        var doctorActive = await db.Doctors.AsNoTracking()
            .Where(d => d.Id == doctorId)
            .Select(d => (bool?)d.IsActive)
            .SingleOrDefaultAsync(cancellationToken);
        if (doctorActive is not true)
        {
            return ScheduleLookupResult.Failed(ScheduleLookupStatus.DoctorNotFound);
        }

        var service = await db.Services.AsNoTracking()
            .Where(s => s.Id == serviceId)
            .Select(s => new { s.IsActive, s.DurationMinutes, s.BufferMinutes })
            .SingleOrDefaultAsync(cancellationToken);
        if (service is not { IsActive: true })
        {
            return ScheduleLookupResult.Failed(ScheduleLookupStatus.ServiceNotFound);
        }

        var offered = await db.DoctorServices.AsNoTracking()
            .AnyAsync(ds => ds.DoctorId == doctorId && ds.ServiceId == serviceId, cancellationToken);
        if (!offered)
        {
            return ScheduleLookupResult.Failed(ScheduleLookupStatus.ServiceNotOfferedByDoctor);
        }

        var weekday = localDate.DayOfWeek;
        var windows = await db.DoctorWorkingHours.AsNoTracking()
            .Where(w => w.DoctorId == doctorId && w.Weekday == weekday)
            .OrderBy(w => w.StartLocalTime)
            .Select(w => new LocalTimeWindow(w.StartLocalTime, w.EndLocalTime))
            .ToListAsync(cancellationToken);

        var exceptions = await db.DoctorScheduleExceptions.AsNoTracking()
            .Where(e => e.DoctorId == doctorId && e.LocalDate == localDate && e.Kind == ScheduleExceptionKind.Closed)
            .Select(e => new { e.StartLocalTime, e.EndLocalTime })
            .ToListAsync(cancellationToken);

        // A closure without times closes the whole day (enforced by ck_doctor_schedule_exceptions_period).
        var closedAllDay = exceptions.Any(e => e.StartLocalTime is null);
        var closures = exceptions
            .Where(e => e.StartLocalTime is not null && e.EndLocalTime is not null)
            .Select(e => new LocalTimeWindow(e.StartLocalTime!.Value, e.EndLocalTime!.Value))
            .OrderBy(w => w.Start)
            .ThenBy(w => w.End)
            .ToList();

        return ScheduleLookupResult.Found(new DoctorDaySchedule(
            doctorId, serviceId, localDate, service.DurationMinutes, service.BufferMinutes, windows, closedAllDay, closures));
    }
}
