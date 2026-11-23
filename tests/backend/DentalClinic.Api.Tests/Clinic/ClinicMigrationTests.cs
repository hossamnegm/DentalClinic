using System.Text.RegularExpressions;
using DentalClinic.Modules.Clinic.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Api.Tests.Clinic;

/// <summary>Applies the real Clinic migrations to brand-new PostgreSQL databases.</summary>
public sealed partial class ClinicMigrationTests(ClinicDatabaseFixture database) : ClinicDatabaseTestBase(database)
{
    private static readonly string[] ExpectedTables =
    [
        "__ef_migrations_history",
        "doctor_schedule_exceptions",
        "doctor_services",
        "doctor_working_hours",
        "doctors",
        "services",
    ];

    [Fact]
    public async Task Migrations_create_the_clinic_schema_on_a_clean_database()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = ClinicDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();

        Assert.Equal(["20261123190250_InitialClinicSchema"], await context.Database.GetPendingMigrationsAsync(Ct));

        await context.Database.MigrateAsync(Ct);

        Assert.Empty(await context.Database.GetPendingMigrationsAsync(Ct));
        Assert.Equal(["20261123190250_InitialClinicSchema"], await context.Database.GetAppliedMigrationsAsync(Ct));
        Assert.False(context.Database.HasPendingModelChanges(), "The EF model has changes not captured in a migration.");

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        Assert.Equal(ExpectedTables, await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'clinic' ORDER BY tablename"));
        Assert.Empty(await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'public'"));
        Assert.Equal(["btree_gist"], await QueryStringsAsync(connection, "SELECT extname FROM pg_extension WHERE extname = 'btree_gist'"));
        Assert.Equal(
            ["EXCLUDE USING gist (doctor_id WITH =, weekday WITH =, clinic.time_range(start_local_time, end_local_time, '[)'::text) WITH &&)"],
            await QueryStringsAsync(connection, "SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = 'ex_doctor_working_hours_no_overlap' AND contype = 'x'"));
    }

    [Fact]
    public async Task All_clinic_tables_columns_constraints_and_indexes_are_snake_case()
    {
        Database.SkipIfUnavailable();
        await using var connection = await OpenConnectionAsync();

        // The EF-owned migrations history table keeps EF's internal column names; everything else is ours.
        var names = new List<string>();
        names.AddRange(await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'clinic' AND tablename <> '__ef_migrations_history'"));
        names.AddRange(await QueryStringsAsync(connection, "SELECT column_name FROM information_schema.columns WHERE table_schema = 'clinic' AND table_name <> '__ef_migrations_history'"));
        names.AddRange(await QueryStringsAsync(connection, "SELECT conname FROM pg_constraint c JOIN pg_class t ON t.oid = c.conrelid WHERE c.connamespace = 'clinic'::regnamespace AND t.relname <> '__ef_migrations_history'"));
        names.AddRange(await QueryStringsAsync(connection, "SELECT indexname FROM pg_indexes WHERE schemaname = 'clinic' AND tablename <> '__ef_migrations_history'"));

        Assert.True(names.Count > 40, $"Expected many names, found {names.Count}.");
        Assert.All(names, name => Assert.Matches(SnakeCase(), name));
    }

    [Fact]
    public async Task Migration_rolls_back_completely_and_reapplies()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = ClinicDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
        var migrator = context.GetService<IMigrator>();
        await context.Database.MigrateAsync(Ct);

        await migrator.MigrateAsync(Migration.InitialDatabase, cancellationToken: Ct);

        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(Ct);
            Assert.Equal(["__ef_migrations_history"], await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'clinic'"));
            Assert.Empty(await QueryStringsAsync(connection, "SELECT typname FROM pg_type WHERE typnamespace = 'clinic'::regnamespace AND typtype IN ('r', 'm')"));
        }

        await context.Database.MigrateAsync(Ct);
        Assert.Empty(await context.Database.GetPendingMigrationsAsync(Ct));
    }

    private static async Task<List<string>> QueryStringsAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var values = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    [GeneratedRegex("^[a-z][a-z0-9_]*$")]
    private static partial Regex SnakeCase();
}
