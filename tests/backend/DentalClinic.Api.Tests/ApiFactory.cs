using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace DentalClinic.Api.Tests;

/// <summary>
/// Hosts the real API in-memory. The environment and connection string are explicit per test so results
/// never depend on the developer machine's environment variables or user-secrets.
/// </summary>
public sealed class ApiFactory(string environment, string? connectionString = null) : WebApplicationFactory<Program>
{
    public const string ThrowingPath = "/__test/throw";
    public const string SensitiveExceptionMessage = "sensitive-detail-must-not-leak";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);

        // Empty string means "not configured" and overrides anything from user-secrets or env vars.
        builder.UseSetting("ConnectionStrings:DentalClinic", connectionString ?? string.Empty);

        builder.ConfigureTestServices(services => services.AddSingleton<IStartupFilter, ThrowingEndpointStartupFilter>());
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
