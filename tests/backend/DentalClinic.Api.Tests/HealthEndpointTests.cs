using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace DentalClinic.Api.Tests;

public sealed class HealthEndpointTests
{
    [Fact]
    public async Task Liveness_returns_healthy_without_database()
    {
        await using var factory = new ApiFactory("Development");
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal("Healthy", body.GetProperty("status").GetString());
        Assert.Contains(body.GetProperty("checks").EnumerateArray(), c => c.GetProperty("name").GetString() == "self");
    }

    [Fact]
    public async Task Readiness_is_unhealthy_when_connection_string_missing()
    {
        await using var factory = new ApiFactory("Development");
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal("Unhealthy", body.GetProperty("status").GetString());
        var postgres = Assert.Single(body.GetProperty("checks").EnumerateArray());
        Assert.Equal("postgres", postgres.GetProperty("name").GetString());
        Assert.Equal("Database connection is not configured.", postgres.GetProperty("description").GetString());
    }

    [Fact]
    public async Task Readiness_does_not_leak_connection_details_when_database_unreachable()
    {
        // Nothing listens on port 1. The password and host must never appear in the response.
        const string password = "not-a-real-password-123";
        await using var factory = new ApiFactory(
            "Development",
            $"Host=127.0.0.1;Port=1;Database=x;Username=u;Password={password};Timeout=2");
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
        var raw = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("Database is unreachable.", raw, StringComparison.Ordinal);
        Assert.DoesNotContain(password, raw, StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.1", raw, StringComparison.Ordinal);
    }

    /// <summary>
    /// Runs only when DENTALCLINIC_TEST_POSTGRES holds a connection string for a reachable database
    /// (for example the docker compose instance). Reported as skipped otherwise.
    /// </summary>
    [Fact]
    public async Task Readiness_is_healthy_when_postgres_is_reachable()
    {
        var connectionString = Environment.GetEnvironmentVariable("DENTALCLINIC_TEST_POSTGRES");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(connectionString), "DENTALCLINIC_TEST_POSTGRES is not set.");

        await using var factory = new ApiFactory("Development", connectionString);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal("Healthy", body.GetProperty("status").GetString());
    }
}
