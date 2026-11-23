using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DentalClinic.Modules.Booking;

/// <summary>
/// Composition entry point for the Booking module (availability and appointment lifecycle, idempotency and calendar allocation).
/// Placeholder only: no features, tables or business rules are implemented yet.
/// </summary>
public static class BookingModule
{
    public static IServiceCollection AddBookingModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        // Register this module's feature-slice handlers and (later) its DbContext here, e.g.
        // services.AddModuleDbContext<BookingDbContext>(schema: "booking");
        return services;
    }

    public static IEndpointRouteBuilder MapBookingEndpoints(this IEndpointRouteBuilder api)
    {
        // Each feature slice maps its own endpoint(s) here. `api` is the host's "/api" route group;
        // routes follow the API contract in docs/BOOKING_WORKFLOW.md (e.g. /api/services), not a module prefix.
        return api;
    }
}
