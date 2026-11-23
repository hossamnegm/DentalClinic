using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace DentalClinic.BuildingBlocks.Persistence;

/// <summary>
/// PostgreSQL / EF Core wiring shared by all modules.
/// </summary>
/// <remarks>
/// The connection string is read from configuration key <c>ConnectionStrings:DentalClinic</c>
/// (environment variable <c>ConnectionStrings__DentalClinic</c>, or .NET user-secrets in development).
/// It is never committed to the repository. When it is missing the application still starts so that
/// liveness probes work; the readiness health check reports the database as unhealthy.
/// </remarks>
public static class PostgresServiceCollectionExtensions
{
    public const string ConnectionStringName = "DentalClinic";

    public const string ReadinessTag = "ready";

    /// <summary>
    /// Registers one shared <see cref="NpgsqlDataSource"/> (connection pool) for the process and a
    /// readiness health check named <c>postgres</c>.
    /// </summary>
    public static IServiceCollection AddDentalClinicPostgres(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddSingleton(_ =>
        {
            var connectionString = configuration.GetConnectionString(ConnectionStringName);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new DatabaseNotConfiguredException(
                    $"Connection string 'ConnectionStrings:{ConnectionStringName}' is not configured.");
            }

            return new NpgsqlDataSourceBuilder(connectionString).Build();
        });

        services.AddHealthChecks()
            .AddCheck<PostgresHealthCheck>("postgres", HealthStatus.Unhealthy, [ReadinessTag]);

        return services;
    }

    /// <summary>
    /// Registers a module-owned <see cref="DbContext"/> on the shared PostgreSQL data source.
    /// Each module owns its own schema; its EF migrations history table is stored in that schema so
    /// module migrations evolve independently. The context itself must call
    /// <c>modelBuilder.HasDefaultSchema(schema)</c> in <c>OnModelCreating</c>.
    /// </summary>
    public static IServiceCollection AddModuleDbContext<TContext>(this IServiceCollection services, string schema)
        where TContext : DbContext
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);

        services.AddDbContext<TContext>((serviceProvider, options) =>
            options.UseNpgsql(
                serviceProvider.GetRequiredService<NpgsqlDataSource>(),
                npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", schema)));

        return services;
    }
}
