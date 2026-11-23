using DentalClinic.Modules.Clinic.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Clinic.Features.ListDoctors;

/// <summary>Public doctor as shown to patients. Contains no administrative fields.</summary>
public sealed record PublicDoctorDto(Guid Id, string Name);

public sealed record PublicDoctorListResponse(IReadOnlyList<PublicDoctorDto> Items);

/// <summary>
/// <c>GET /api/doctors</c> — anonymous, read-only. Returns active doctors only, ordered by name then id
/// (deterministic). The list is small (one doctor today), so it is not paginated; the <c>items</c> wrapper
/// leaves room to add paging later without a breaking change.
/// </summary>
internal static class ListDoctorsEndpoint
{
    public static void Map(IEndpointRouteBuilder api) =>
        api.MapGet("/doctors", HandleAsync)
            .WithName("ListDoctors")
            .WithTags("Clinic catalog")
            .AllowAnonymous();

    internal static async Task<Ok<PublicDoctorListResponse>> HandleAsync(ClinicDbContext db, CancellationToken cancellationToken)
    {
        var items = await db.Doctors
            .AsNoTracking()
            .Where(d => d.IsActive)
            .OrderBy(d => d.Name)
            .ThenBy(d => d.Id)
            .Select(d => new PublicDoctorDto(d.Id, d.Name))
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(new PublicDoctorListResponse(items));
    }
}
