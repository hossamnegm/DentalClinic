using System.Threading.RateLimiting;
using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.Booking.Availability;
using DentalClinic.Modules.Booking.Features.AdminAppointments;
using DentalClinic.Modules.Booking.Features.AdminBookingSettings;
using DentalClinic.Modules.Booking.Features.AdminCalendarBlocks;
using DentalClinic.Modules.Booking.Features.CreateAppointment;
using DentalClinic.Modules.Booking.Features.GetAvailability;
using DentalClinic.Modules.Booking.Features.PatientSelfService;
using DentalClinic.Modules.Booking.Features.StaffBooking;
using DentalClinic.Modules.Booking.Outbox;
using DentalClinic.Modules.Booking.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace DentalClinic.Modules.Booking;

/// <summary>
/// Composition entry point for the Booking module (availability and appointment lifecycle, idempotency and calendar allocation).
/// MVP-003: calendar occupancy and read-only availability. MVP-004: the transactional booking command, idempotency
/// records and the transactional outbox with its dispatcher.
/// </summary>
/// <remarks>
/// Other modules are reached only through contracts: <c>IClinicScheduleReader</c> (Clinic), <c>IPatientVerification</c>
/// (Patients) and <c>IAppointmentNotificationSender</c> (Notifications). The host must register those modules and
/// add the rate limiter middleware.
/// </remarks>
public static class BookingModule
{
    public const string BookingRateLimitPolicy = "booking";

    public static IServiceCollection AddBookingModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddModuleDbContext<BookingDbContext>(BookingDbContext.Schema);

        // MVP-012 (DEC-024): the clinic booking policy (zone, grid, lead time, horizon) is ONE Booking-owned database
        // row, read fresh by every consumer (no cache, no configuration fallback). The superseded Booking:Availability
        // section is bound only to refuse startup while a deployment still sets it (operator reconciliation).
        services.AddScoped<BookingPolicyStore>();
        services.AddOptions<LegacyAvailabilitySettings>()
            .Bind(configuration.GetSection(LegacyAvailabilitySettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<LegacyAvailabilitySettings>, LegacyAvailabilitySettingsValidator>();
        services.AddScoped<BookingSettingsHandler>();
        services.TryAddSingleton<IBookingSettingsObserver, NoOpBookingSettingsObserver>();
        services.TryAddSingleton(TimeProvider.System);

        services.AddOptions<AppointmentOptions>()
            .Bind(configuration.GetSection(AppointmentOptions.SectionName))
            .Validate(o => o.IdempotencyRetentionHours is >= 1 and <= 168, "Booking:Appointments:IdempotencyRetentionHours must be 1-168.")
            .Validate(o => o.RequestsPerMinutePerClient is >= 1 and <= 600, "Booking:Appointments:RequestsPerMinutePerClient must be 1-600.")
            .ValidateOnStart();
        services.AddScoped<CreateAppointmentHandler>();
        services.AddScoped<BookingReadiness>();
        services.TryAddSingleton<IBookingAttemptObserver, NoOpBookingAttemptObserver>();

        // MVP-006 staff appointment commands (DEC-019).
        services.AddOptions<AdminOperationOptions>()
            .Bind(configuration.GetSection(AdminOperationOptions.SectionName))
            .Validate(o => o.IdempotencyRetentionHours is >= 1 and <= 168, "Booking:AdminOperations:IdempotencyRetentionHours must be 1-168.")
            .ValidateOnStart();
        services.AddScoped<AppointmentLifecycleHandler>();

        // MVP-007: read-only contract for Clinic schedule writers (impact checks under the exclusive schedule lock).
        services.AddScoped<DentalClinic.Modules.Booking.Contracts.IFutureAppointmentReader, Features.FutureAppointmentReader>();
        services.AddScoped<DentalClinic.Modules.Booking.Contracts.IBookingPolicyReader, Features.BookingPolicyReader>(); // MVP-013 provisioning preflight (read-only)
        services.TryAddSingleton<ILifecycleAttemptObserver, NoOpLifecycleAttemptObserver>();

        // MVP-008 staff manual calendar blocks (DEC-021).
        services.AddScoped<CalendarBlockHandler>();
        services.TryAddSingleton<ICalendarBlockObserver, NoOpCalendarBlockObserver>();

        // MVP-009 patient self-service lookup and cancellation (DEC-022).
        services.AddScoped<PatientBookingHandler>();
        services.TryAddSingleton<IPatientCancellationObserver, NoOpPatientCancellationObserver>();

        // MVP-010 staff-created bookings (DEC-023): staff session, no OTP; patient registration via Patients' contract.
        services.AddScoped<StaffBookingHandler>();
        services.TryAddSingleton<IStaffBookingObserver, NoOpStaffBookingObserver>();

        // EDHR-002B: appointment subjects, and booking-derived review signals for the owner's identity commands.
        services.TryAddSingleton<ISubjectAssignmentObserver, NoOpSubjectAssignmentObserver>();
        services.AddScoped<DentalClinic.Modules.Booking.Contracts.IBookingIdentitySignalReader, Features.BookingIdentitySignalReader>();

        // EDHR-002C: batched patient appointment summaries (directory, profile, merge preview).
        services.AddScoped<DentalClinic.Modules.Booking.Contracts.IPatientAppointmentSummaryReader, Features.PatientAppointmentSummaryReader>();

        services.AddOptions<OutboxOptions>()
            .Bind(configuration.GetSection(OutboxOptions.SectionName))
            .Validate(o => o.PollIntervalSeconds is >= 1 and <= 300 && o.BatchSize is >= 1 and <= 500
                           && o.MaxAttempts is >= 1 and <= 50 && o.BaseBackoffSeconds is >= 1 && o.MaxBackoffSeconds >= o.BaseBackoffSeconds
                           && o.LeaseSeconds is >= 10 and <= 3600 && o.NoRecipientDeferSeconds is >= 60 and <= 86400,
                "Booking:Outbox settings are out of bounds.")
            .ValidateOnStart();
        services.AddScoped<OutboxDispatcher>();
        services.AddHostedService<OutboxWorker>();

        services.AddRateLimiter(limiter => limiter.AddPolicy(BookingRateLimitPolicy, http =>
        {
            var perMinute = http.RequestServices.GetRequiredService<IOptions<AppointmentOptions>>().Value.RequestsPerMinutePerClient;
            var client = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            return RateLimitPartition.GetFixedWindowLimiter($"booking:{client}", _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = perMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            });
        }));

        return services;
    }

    public static IEndpointRouteBuilder MapBookingEndpoints(this IEndpointRouteBuilder api)
    {
        // `api` is the host's "/api" route group; routes follow docs/BOOKING_WORKFLOW.md.
        GetAvailabilityEndpoint.Map(api);   // GET /api/availability
        CreateAppointmentEndpoint.Map(api); // POST /api/appointments, GET /api/booking/capabilities
        PatientBookingEndpoints.Map(api);   // MVP-009: POST /api/manage-booking/lookup, POST /api/manage-booking/cancel
        return api;
    }

    /// <summary>
    /// Maps read-only staff endpoints onto the host's protected <c>/api/admin</c> group (clinic_admin policy, no-store,
    /// CSRF-checked writes). Booking itself does not know the policy: protection is the host group's default.
    /// </summary>
    public static IEndpointRouteBuilder MapBookingAdminEndpoints(this IEndpointRouteBuilder admin)
    {
        AdminAppointmentsEndpoint.Map(admin); // GET /api/admin/appointments, GET /api/admin/appointments/{reference}
        StaffBookingEndpoint.Map(admin);      // MVP-010: POST /api/admin/appointments (staff booking)
        CalendarBlockEndpoints.Map(admin);    // MVP-008: GET/POST /api/admin/calendar/blocks, POST …/{id}/release
        BookingSettingsEndpoints.Map(admin);  // MVP-012: GET/PUT /api/admin/booking-settings
        Features.AdminReports.AppointmentReportEndpoint.Map(admin); // MVP-015: GET /api/admin/reports/appointments (read-only)
        return admin;
    }
}
