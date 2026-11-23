using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DentalClinic.Modules.Notifications;

/// <summary>
/// Composition entry point for the Notifications module (outbox processing and external messaging integrations).
/// Placeholder only: no features, tables or business rules are implemented yet.
/// </summary>
public static class NotificationsModule
{
    public static IServiceCollection AddNotificationsModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        // Register this module's feature-slice handlers and (later) its DbContext here, e.g.
        // services.AddModuleDbContext<NotificationsDbContext>(schema: "notifications");
        return services;
    }

    public static IEndpointRouteBuilder MapNotificationsEndpoints(this IEndpointRouteBuilder api)
    {
        // Each feature slice maps its own endpoint(s) here. `api` is the host's "/api" route group;
        // routes follow the API contract in docs/BOOKING_WORKFLOW.md (e.g. /api/services), not a module prefix.
        return api;
    }
}
