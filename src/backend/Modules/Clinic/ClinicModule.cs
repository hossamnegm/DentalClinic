using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.Clinic.Features.ListDoctors;
using DentalClinic.Modules.Clinic.Features.ListServices;
using DentalClinic.Modules.Clinic.Features.Schedules;
using DentalClinic.Modules.Clinic.Persistence;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DentalClinic.Modules.Clinic;

/// <summary>
/// Composition entry point for the Clinic module (doctors, services, schedules, schedule exceptions).
/// Exposes only anonymous read-only catalog endpoints. There are no write endpoints until admin
/// authentication/authorization exists (DEC-007).
/// </summary>
public static class ClinicModule
{
    public static IServiceCollection AddClinicModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddModuleDbContext<ClinicDbContext>(ClinicDbContext.Schema);

        // Clinic-owned read contract for other modules (DentalClinic.Modules.Clinic.Contracts).
        services.AddScoped<IClinicScheduleReader, ClinicScheduleReader>();
        services.AddScoped<IClinicDirectory, ClinicDirectory>();
        return services;
    }

    public static IEndpointRouteBuilder MapClinicEndpoints(this IEndpointRouteBuilder api)
    {
        // `api` is the host's "/api" route group; routes follow docs/BOOKING_WORKFLOW.md.
        ListDoctorsEndpoint.Map(api);   // GET /api/doctors
        ListServicesEndpoint.Map(api);  // GET /api/services
        return api;
    }
}
