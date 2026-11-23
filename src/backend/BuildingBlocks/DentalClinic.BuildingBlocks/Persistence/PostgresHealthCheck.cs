using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.BuildingBlocks.Persistence;

/// <summary>
/// Readiness check: opens a pooled connection and runs <c>SELECT 1</c>.
/// Failure descriptions are deliberately generic so connection details never reach the response.
/// </summary>
internal sealed class PostgresHealthCheck(IServiceProvider serviceProvider) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        NpgsqlDataSource dataSource;
        try
        {
            dataSource = serviceProvider.GetRequiredService<NpgsqlDataSource>();
        }
        catch (DatabaseNotConfiguredException)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, "Database connection is not configured.");
        }

        try
        {
            await using var command = dataSource.CreateCommand("SELECT 1");
            await command.ExecuteScalarAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, "Database is unreachable.", ex);
        }
    }
}
