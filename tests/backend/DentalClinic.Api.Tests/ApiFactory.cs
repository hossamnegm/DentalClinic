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
    TimeProvider? timeProvider = null,
    Action<IServiceCollection>? configureServices = null) : WebApplicationFactory<Program>
{
    public const string ThrowingPath = "/__test/throw";
    public const string SensitiveExceptionMessage = "sensitive-detail-must-not-leak";

    /// <summary>
    /// Clients talk HTTPS (as production does) so <c>Secure</c> / <c>__Host-</c> cookies are stored and sent back.
    /// </summary>
    public static readonly Uri BaseAddress = new("https://localhost");

    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        client.BaseAddress = BaseAddress;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);

        // Empty string means "not configured" and overrides anything from user-secrets or env vars.
        builder.UseSetting("ConnectionStrings:DentalClinic", connectionString ?? string.Empty);

        // Policies and transports are never taken from the machine: empty/off unless the test supplies them.
        builder.UseSetting("Booking:Availability:TimeZoneId", string.Empty);
        builder.UseSetting("Patients:Otp:CodeLifetimeMinutes", string.Empty);
        builder.UseSetting("Patients:OtpSecrets:CurrentKeyId", string.Empty);
        builder.UseSetting("Notifications:DevelopmentTransport:Enabled", "false");
        builder.UseSetting("Booking:Outbox:WorkerEnabled", "false"); // tests dispatch explicitly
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

            configureServices?.Invoke(services);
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

/// <summary>A clock that only moves when the test says so.</summary>
public sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
{
    private DateTimeOffset now = utcNow;

    public override DateTimeOffset GetUtcNow() => now;

    public void Advance(TimeSpan by) => now += by;
}

/// <summary>Collects every formatted log message so tests can prove secrets and PII are never logged.</summary>
public sealed class CapturingLoggerProvider : Microsoft.Extensions.Logging.ILoggerProvider
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> messages = new();

    public IReadOnlyList<string> Messages => [.. messages];

    public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Logger(categoryName, messages);

    public void Dispose()
    {
    }

    private sealed class Logger(string category, System.Collections.Concurrent.ConcurrentQueue<string> sink) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            sink.Enqueue(category + ": " + formatter(state, exception) + " " + exception);
    }
}
