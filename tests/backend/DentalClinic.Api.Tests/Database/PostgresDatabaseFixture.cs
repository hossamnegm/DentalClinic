using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.Booking;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.Clinic;
using DentalClinic.Modules.Clinic.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Api.Tests.Database;

[CollectionDefinition(Name)]
public sealed class PostgresDatabaseCollection : ICollectionFixture<PostgresDatabaseFixture>
{
    public const string Name = "PostgreSQL database";
}

/// <summary>
/// Real-PostgreSQL test databases for the Clinic and Booking modules.
/// </summary>
/// <remarks>
/// <para>Requires <c>DENTALCLINIC_TEST_POSTGRES</c>: a connection string whose user may <c>CREATE DATABASE</c>
/// (the docker compose user can). Without it, every test using this fixture is reported as skipped.</para>
/// <para>Isolation: each test run creates its own databases named <c>dc_test_&lt;guid&gt;</c>, applies the real
/// EF migrations of every module, and drops <b>only the databases it created</b> when the run ends. The database
/// named in the connection string itself is only used to issue CREATE/DROP DATABASE and is never modified.</para>
/// </remarks>
public sealed class PostgresDatabaseFixture : IAsyncLifetime
{
    public const string EnvironmentVariable = "DENTALCLINIC_TEST_POSTGRES";
    private const string DatabasePrefix = "dc_test_";

    private readonly string? adminConnectionString = Environment.GetEnvironmentVariable(EnvironmentVariable);
    private readonly List<string> createdDatabases = [];
    private ServiceProvider? services;

    public bool IsAvailable => !string.IsNullOrWhiteSpace(adminConnectionString);

    /// <summary>Connection string of the shared, migrated database used by most tests.</summary>
    public string ConnectionString { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        if (!IsAvailable)
        {
            return;
        }

        ConnectionString = await CreateDatabaseAsync();
        services = BuildServices(ConnectionString);
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ClinicDbContext>().Database.MigrateAsync();
        await scope.ServiceProvider.GetRequiredService<BookingDbContext>().Database.MigrateAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (services is not null)
        {
            await services.DisposeAsync();
        }

        NpgsqlConnection.ClearAllPools();
        foreach (var name in createdDatabases)
        {
            await ExecuteAdminAsync($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)");
        }
    }

    public void SkipIfUnavailable() =>
        Assert.SkipUnless(IsAvailable, $"{EnvironmentVariable} is not set; real-PostgreSQL tests skipped.");

    /// <summary>Creates an empty, unmigrated database owned by this test run and returns its connection string.</summary>
    public async Task<string> CreateDatabaseAsync()
    {
        var name = DatabasePrefix + Guid.NewGuid().ToString("N");
        await ExecuteAdminAsync($"CREATE DATABASE \"{name}\"");
        createdDatabases.Add(name);
        return new NpgsqlConnectionStringBuilder(adminConnectionString) { Database = name }.ConnectionString;
    }

    /// <summary>Removes all Clinic and Booking rows from the shared database (schemas and migrations stay).</summary>
    public async Task ResetAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "TRUNCATE booking.calendar_entries, " +
            "clinic.doctor_schedule_exceptions, clinic.doctor_working_hours, clinic.doctor_services, clinic.services, clinic.doctors",
            connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Production module wiring (AddDentalClinicPostgres + Clinic + Booking) pointed at the given database.</summary>
    internal static ServiceProvider BuildServices(string connectionString, IDictionary<string, string?>? settings = null)
    {
        var values = new Dictionary<string, string?> { ["ConnectionStrings:DentalClinic"] = connectionString };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddDentalClinicPostgres(configuration);
        collection.AddClinicModule(configuration);
        collection.AddBookingModule(configuration);
        return collection.BuildServiceProvider(validateScopes: true);
    }

    /// <summary>A scope with its own module DbContexts on the shared database. Dispose the scope.</summary>
    internal AsyncServiceScope CreateScope() =>
        (services ?? throw new InvalidOperationException("Fixture not initialized.")).CreateAsyncScope();

    private async Task ExecuteAdminAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
