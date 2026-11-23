using DentalClinic.Modules.Clinic.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Clinic.Features.ListServices;

/// <summary>
/// Public service as shown to patients. <see cref="DoctorIds"/> lists the active doctors who offer it.
/// Buffer time, price (no approved currency yet) and activation flags are deliberately not exposed.
/// </summary>
public sealed record PublicServiceDto(Guid Id, string Name, int DurationMinutes, IReadOnlyList<Guid> DoctorIds);

public sealed record PublicServiceListResponse(IReadOnlyList<PublicServiceDto> Items);

/// <summary>
/// <c>GET /api/services</c> — anonymous, read-only. Returns services available for online booking:
/// the service is active <b>and</b> at least one active doctor offers it. Ordered by name then id;
/// <c>doctorIds</c> ordered by id. Not paginated (small catalog); the <c>items</c> wrapper allows paging later.
/// Availability is not computed here.
/// </summary>
internal static class ListServicesEndpoint
{
    public static void Map(IEndpointRouteBuilder api) =>
        api.MapGet("/services", HandleAsync)
            .WithName("ListServices")
            .WithTags("Clinic catalog")
            .AllowAnonymous();

    internal static async Task<Ok<PublicServiceListResponse>> HandleAsync(ClinicDbContext db, CancellationToken cancellationToken)
    {
        var items = await db.Services
            .AsNoTracking()
            .Where(s => s.IsActive && db.DoctorServices.Any(ds => ds.ServiceId == s.Id && ds.Doctor.IsActive))
            .OrderBy(s => s.Name)
            .ThenBy(s => s.Id)
            .Select(s => new PublicServiceDto(
                s.Id,
                s.Name,
                s.DurationMinutes,
                db.DoctorServices
                    .Where(ds => ds.ServiceId == s.Id && ds.Doctor.IsActive)
                    .OrderBy(ds => ds.DoctorId)
                    .Select(ds => ds.DoctorId)
                    .ToList()))
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(new PublicServiceListResponse(items));
    }
}
