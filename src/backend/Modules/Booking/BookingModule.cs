using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.Booking.Availability;
using DentalClinic.Modules.Booking.Features.GetAvailability;
using DentalClinic.Modules.Booking.Persistence;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DentalClinic.Modules.Booking;

/// <summary>
/// Composition entry point for the Booking module (availability and appointment lifecycle, idempotency and calendar allocation).
/// MVP-003 adds calendar occupancy persistence and the read-only availability endpoint. There is no booking
/// creation, OTP or write endpoint yet.
/// </summary>
/// <remarks>
/// Clinic data (doctors, services, schedules) is read only through <c>IClinicScheduleReader</c> from
/// <c>DentalClinic.Modules.Clinic.Contracts</c>, implemented and registered by the Clinic module. The host must
/// therefore also call <c>AddClinicModule</c>.
/// </remarks>
public static class BookingModule
{
    public static IServiceCollection AddBookingModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddModuleDbContext<BookingDbContext>(BookingDbContext.Schema);

        // Policy values are unapproved business decisions: bound from configuration, validated per request,
        // and never defaulted (availability fails closed with 503 when incomplete).
        services.AddOptions<AvailabilityOptions>().Bind(configuration.GetSection(AvailabilityOptions.SectionName));
        services.AddSingleton<AvailabilityPolicyProvider>();
        services.TryAddSingleton(TimeProvider.System);
        return services;
    }

    public static IEndpointRouteBuilder MapBookingEndpoints(this IEndpointRouteBuilder api)
    {
        // `api` is the host's "/api" route group; routes follow docs/BOOKING_WORKFLOW.md.
        GetAvailabilityEndpoint.Map(api); // GET /api/availability
        return api;
    }
}
