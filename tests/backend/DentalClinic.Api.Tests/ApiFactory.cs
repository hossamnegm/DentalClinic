using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DentalClinic.Api.Tests;

/// <summary>
/// Hosts the real API in-memory. The environment, connection string and any extra settings are explicit per test
/// so results never depend on the developer machine's environment variables or user-secrets.
/// </summary>
/// <param name="settings">Extra configuration. Keys <c>TestPolicy:*</c> (TimeZoneId, SlotIncrementMinutes,
/// MinimumLeadTimeMinutes, MaximumDaysAhead) are NOT configuration: they are a test seam that writes the database booking
/// policy row (MVP-012) when the host starts; an empty <c>TestPolicy:TimeZoneId</c> removes the row (not configured).</param>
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
        // (The booking policy is a database row since MVP-012; Booking:Availability is only checked for leftovers.)
        builder.UseSetting("Booking:Availability:TimeZoneId", string.Empty);
        builder.UseSetting("Patients:Otp:CodeLifetimeMinutes", string.Empty);
        builder.UseSetting("Patients:OtpSecrets:CurrentKeyId", string.Empty);
        builder.UseSetting("Notifications:DevelopmentTransport:Enabled", "false");
        builder.UseSetting("Booking:Outbox:WorkerEnabled", "false"); // tests dispatch explicitly
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            if (!key.StartsWith(TestPolicyPrefix, StringComparison.Ordinal))
            {
                builder.UseSetting(key, value);
            }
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

    public const string TestPolicyPrefix = "TestPolicy:";

    /// <summary>Writes the requested test policy (if any) into the database before the host starts.</summary>
    protected override IHost CreateHost(IHostBuilder builder)
    {
        var policy = (settings ?? new Dictionary<string, string?>())
            .Where(p => p.Key.StartsWith(TestPolicyPrefix, StringComparison.Ordinal))
            .ToDictionary(p => p.Key[TestPolicyPrefix.Length..], p => p.Value, StringComparer.Ordinal);
        if (policy.Count > 0 && !string.IsNullOrEmpty(connectionString) && !connectionString.StartsWith("Host=unused", StringComparison.Ordinal))
        {
            try
            {
                ReplacePolicy(
                    connectionString,
                    policy.GetValueOrDefault("TimeZoneId") ?? "Africa/Cairo",
                    int.Parse(policy.GetValueOrDefault("SlotIncrementMinutes") ?? "15", System.Globalization.CultureInfo.InvariantCulture),
                    int.Parse(policy.GetValueOrDefault("MinimumLeadTimeMinutes") ?? "60", System.Globalization.CultureInfo.InvariantCulture),
                    int.Parse(policy.GetValueOrDefault("MaximumDaysAhead") ?? "30", System.Globalization.CultureInfo.InvariantCulture));
            }
            catch (Npgsql.NpgsqlException ex) when (ex is not Npgsql.PostgresException)
            {
                // A deliberately unreachable database (fail-closed tests): there is no row to write.
            }
        }

        return base.CreateHost(builder);
    }

    /// <summary>
    /// Replaces the singleton policy row (version 1, no actor) and empties its audit, or removes the row when
    /// <paramref name="timeZoneId"/> is empty. TRUNCATE is the only way around the row's UPDATE/DELETE guards (test-only).
    /// </summary>
    public static void ReplacePolicy(string connectionString, string timeZoneId, int slot, int lead, int days)
    {
        using var connection = new Npgsql.NpgsqlConnection(connectionString);
        connection.Open();
        using var command = new Npgsql.NpgsqlCommand(
            "TRUNCATE booking.booking_policy_history, booking.booking_policy; " +
            (timeZoneId.Length == 0
                ? string.Empty
                : "INSERT INTO booking.booking_policy VALUES (1, @zone, @slot, @lead, @days, 1, now(), NULL);"),
            connection);
        command.Parameters.AddWithValue("zone", timeZoneId);
        command.Parameters.AddWithValue("slot", slot);
        command.Parameters.AddWithValue("lead", lead);
        command.Parameters.AddWithValue("days", days);
        command.ExecuteNonQuery();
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
