using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.Clinic.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Clinic.Features.Schedules;

/// <summary>Clinic's implementation of <see cref="IClinicDirectory"/>: two bounded queries per call.</summary>
internal sealed class ClinicDirectory(ClinicDbContext db) : IClinicDirectory
{
    public async Task<ClinicLabels> GetLabelsAsync(IReadOnlyCollection<Guid> doctorIds, IReadOnlyCollection<Guid> serviceIds, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(doctorIds.Count, IClinicDirectory.MaxIdsPerCall);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(serviceIds.Count, IClinicDirectory.MaxIdsPerCall);
        var doctors = doctorIds.Distinct().ToArray();
        var services = serviceIds.Distinct().ToArray();

        var doctorNames = doctors.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.Doctors.AsNoTracking().Where(d => doctors.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Name, cancellationToken);
        var serviceNames = services.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.Services.AsNoTracking().Where(s => services.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, cancellationToken);
        return new ClinicLabels(doctorNames, serviceNames);
    }
}
