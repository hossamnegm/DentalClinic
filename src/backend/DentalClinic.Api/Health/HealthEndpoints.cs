using System.Text.Json;
using DentalClinic.BuildingBlocks.Persistence;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace DentalClinic.Api.Health;

/// <summary>
/// <list type="bullet">
/// <item><c>GET /health</c> — liveness: the process is up. No external dependencies.</item>
/// <item><c>GET /health/ready</c> — readiness: dependencies (PostgreSQL) are reachable.</item>
/// </list>
/// Both return 200 when Healthy/Degraded and 503 when Unhealthy.
/// </summary>
public static class HealthEndpoints
{
    public const string LivenessTag = "live";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IHealthChecksBuilder AddLivenessCheck(this IHealthChecksBuilder builder) =>
        builder.AddCheck("self", () => HealthCheckResult.Healthy(), [LivenessTag]);

    public static IEndpointRouteBuilder MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapHealthChecks("/health", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains(LivenessTag),
            ResponseWriter = WriteResponse,
        });

        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains(PostgresServiceCollectionExtensions.ReadinessTag),
            ResponseWriter = WriteResponse,
        });

        return app;
    }

    // Writes status and per-check descriptions only; exception messages and connection details are omitted.
    private static Task WriteResponse(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json; charset=utf-8";

        var body = new
        {
            status = report.Status.ToString(),
            totalDurationMs = Math.Round(report.TotalDuration.TotalMilliseconds, 1),
            checks = report.Entries.Select(entry => new
            {
                name = entry.Key,
                status = entry.Value.Status.ToString(),
                description = entry.Value.Description,
            }),
        };

        return context.Response.WriteAsync(JsonSerializer.Serialize(body, JsonOptions));
    }
}
