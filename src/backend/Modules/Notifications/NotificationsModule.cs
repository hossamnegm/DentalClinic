using System.Text.RegularExpressions;
using DentalClinic.Modules.Notifications.Contracts;
using DentalClinic.Modules.Notifications.Transports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DentalClinic.Modules.Notifications;

/// <summary>
/// Composition entry point for the Notifications module (messaging transports for OTP codes and booking
/// notifications). No real provider is approved yet, so outside opted-in Development every transport is
/// "unconfigured" and refuses to send.
/// </summary>
public static partial class NotificationsModule
{
    public const string DevelopmentTransportSetting = "Notifications:DevelopmentTransport:Enabled";
    public const string DevelopmentInboxPath = "/dev/otp-inbox/latest";

    /// <summary>
    /// True only in the Development environment with explicit opt-in. Any other environment ignores the flag.
    /// </summary>
    public static bool IsDevelopmentTransportEnabled(IConfiguration configuration, IHostEnvironment environment) =>
        environment.IsDevelopment() && configuration.GetValue<bool>(DevelopmentTransportSetting);

    public static IServiceCollection AddNotificationsModule(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        services.TryAddSingleton(TimeProvider.System);
        if (IsDevelopmentTransportEnabled(configuration, environment))
        {
            services.AddSingleton<DevelopmentMessageInbox>();
            services.AddSingleton<IOtpSender, DevelopmentOtpSender>();
            services.AddScoped<IAppointmentNotificationSender, DevelopmentAppointmentNotificationSink>();
        }
        else
        {
            services.AddSingleton<IOtpSender, UnconfiguredOtpSender>();
            services.AddSingleton<IAppointmentNotificationSender, UnconfiguredAppointmentNotificationSender>();
        }

        return services;
    }

    public static IEndpointRouteBuilder MapNotificationsEndpoints(this IEndpointRouteBuilder api)
    {
        // No public notification endpoints.
        return api;
    }

    /// <summary>
    /// LOCAL DEVELOPMENT ONLY: <c>POST /dev/otp-inbox/latest</c> with <c>{"phone":"+..."}</c> returns the latest
    /// unexpired code from <see cref="DevelopmentMessageInbox"/>. It is mapped only when the development transport is
    /// enabled (Development + opt-in), lives outside <c>/api</c> (not proxied to the browser app), takes the phone in
    /// the body (never the URL) and answers only loopback clients. Tests prove it is absent in Production.
    /// </summary>
    public static IEndpointRouteBuilder MapNotificationsDevelopmentEndpoints(
        this IEndpointRouteBuilder app, IConfiguration configuration, IHostEnvironment environment)
    {
        if (!IsDevelopmentTransportEnabled(configuration, environment))
        {
            return app;
        }

        app.MapPost(DevelopmentInboxPath, (DevelopmentInboxRequest request, HttpContext http, DevelopmentMessageInbox inbox, TimeProvider clock) =>
            {
                if (http.Connection.RemoteIpAddress is not { } remote || !System.Net.IPAddress.IsLoopback(remote))
                {
                    return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Forbidden.",
                        extensions: new Dictionary<string, object?> { ["code"] = "dev.loopback_only" });
                }

                if (request.Phone is not { } phone || !E164().IsMatch(phone))
                {
                    return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid phone.",
                        extensions: new Dictionary<string, object?> { ["code"] = "dev.invalid_phone" });
                }

                return inbox.LatestCode(phone, clock.GetUtcNow().UtcDateTime) is { } message
                    ? Results.Ok(new DevelopmentInboxResponse(message.ChallengeId, message.Code, message.ExpiresAtUtc))
                    : Results.NotFound();
            })
            .ExcludeFromDescription();

        return app;
    }

    [GeneratedRegex(@"^\+[1-9]\d{7,14}$")]
    private static partial Regex E164();
}

public sealed record DevelopmentInboxRequest(string? Phone);

public sealed record DevelopmentInboxResponse(Guid ChallengeId, string Code, DateTime ExpiresAtUtc);
