using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DentalClinic.Api.Tests;

/// <summary>
/// Hosts the real API in-memory. The environment, connection string and any extra settings are explicit per test
/// so results never depend on the developer machine's environment variables or user-secrets.
/// </summary>
/// <param name="settings">Extra configuration (for example <c>Booking:Availability:*</c>).</param>
/// <param name="timeProvider">Replaces the system clock, so time-dependent results are deterministic.</param>
public sealed class ApiFactory(
    string environment,
    string? connectionString = null,
    IReadOnlyDictionary<string, string?>? settings = null,
    TimeProvider? timeProvider = null) : WebApplicationFactory<Program>
{
    public const string ThrowingPath = "/__test/throw";
    public const string SensitiveExceptionMessage = "sensitive-detail-must-not-leak";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);

        // Empty string means "not configured" and overrides anything from user-secrets or env vars.
        builder.UseSetting("ConnectionStrings:DentalClinic", connectionString ?? string.Empty);

        // Availability policy is never taken from the machine: empty unless the test supplies it.
        builder.UseSetting("Booking:Availability:TimeZoneId", string.Empty);
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter, ThrowingEndpointStartupFilter>();
            if (timeProvider is not null)
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(timeProvider);
            }
        });
    }

    /// <summary>
    /// Adds a test-only route that throws. It is appended after the app's own pipeline, so it runs
    /// inside the app's exception handler exactly like a real endpoint would.
    /// </summary>
    private sealed class ThrowingEndpointStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            next(app);
            app.Map(ThrowingPath, branch => branch.Run(_ => throw new InvalidOperationException(SensitiveExceptionMessage)));
        };
    }
}

/// <summary>A clock frozen at one instant.</summary>
public sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => utcNow;
}
