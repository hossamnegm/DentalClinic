namespace DentalClinic.Modules.Clinic.Contracts;

/// <summary>
/// Display labels of doctors and services for other modules (Booking's admin appointment list). Batched: one call
/// per page of results, never one per row. Inactive doctors and services are included (history must stay readable).
/// Implemented and registered by the Clinic module.
/// </summary>
public interface IClinicDirectory
{
    /// <summary>At most <see cref="MaxIdsPerCall"/> ids of each kind. Unknown ids are simply absent from the result.</summary>
    Task<ClinicLabels> GetLabelsAsync(IReadOnlyCollection<Guid> doctorIds, IReadOnlyCollection<Guid> serviceIds, CancellationToken cancellationToken);

    const int MaxIdsPerCall = 500;
}

public sealed record ClinicLabels(IReadOnlyDictionary<Guid, string> DoctorNames, IReadOnlyDictionary<Guid, string> ServiceNames);
