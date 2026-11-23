using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DentalClinic.Modules.IdentityAccess;

/// <summary>
/// Composition entry point for the Identity & Access module (admin users, roles, permissions and security audit).
/// Placeholder only: no features, tables or business rules are implemented yet.
/// </summary>
public static class IdentityAccessModule
{
    public static IServiceCollection AddIdentityAccessModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        // Register this module's feature-slice handlers and (later) its DbContext here, e.g.
        // services.AddModuleDbContext<IdentityAccessDbContext>(schema: "identity_access");
        return services;
    }

    public static IEndpointRouteBuilder MapIdentityAccessEndpoints(this IEndpointRouteBuilder api)
    {
        // Each feature slice maps its own endpoint(s) here. `api` is the host's "/api" route group;
        // routes follow the API contract in docs/BOOKING_WORKFLOW.md (e.g. /api/services), not a module prefix.
        return api;
    }
}
