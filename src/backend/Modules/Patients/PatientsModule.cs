using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DentalClinic.Modules.Patients;

/// <summary>
/// Composition entry point for the Patients module (patient contact and verified identity).
/// Placeholder only: no features, tables or business rules are implemented yet.
/// </summary>
public static class PatientsModule
{
    public static IServiceCollection AddPatientsModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        // Register this module's feature-slice handlers and (later) its DbContext here, e.g.
        // services.AddModuleDbContext<PatientsDbContext>(schema: "patients");
        return services;
    }

    public static IEndpointRouteBuilder MapPatientsEndpoints(this IEndpointRouteBuilder api)
    {
        // Each feature slice maps its own endpoint(s) here. `api` is the host's "/api" route group;
        // routes follow the API contract in docs/BOOKING_WORKFLOW.md (e.g. /api/services), not a module prefix.
        return api;
    }
}
