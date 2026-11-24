using System.Text.RegularExpressions;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.Clinic.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Api.Tests.Booking;

/// <summary>Applies the real Booking migrations to brand-new PostgreSQL databases.</summary>
public sealed partial class BookingMigrationTests(PostgresDatabaseFixture database) : DatabaseTestBase(database)
{
    private const string Migration = "20261124061356_InitialBookingSchema";

    [Fact]
    public async Task Migration_creates_the_booking_schema_on_a_clean_database_independently_of_Clinic()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<BookingDbContext>();

        // Booking first, on a database where the Clinic migration has not run: no ordering dependency.
        Assert.Equal([Migration], await context.Database.GetPendingMigrationsAsync(Ct));
        await context.Database.MigrateAsync(Ct);

        Assert.Empty(await context.Database.GetPendingMigrationsAsync(Ct));
        Assert.Equal([Migration], await context.Database.GetAppliedMigrationsAsync(Ct));
        Assert.False(context.Database.HasPendingModelChanges(), "The EF model has changes not captured in a migration.");

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        Assert.Equal(["__ef_migrations_history", "calendar_entries"],
            await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'booking' ORDER BY tablename"));
        Assert.Empty(await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname IN ('public', 'clinic')"));
        Assert.Equal(["btree_gist"], await QueryStringsAsync(connection, "SELECT extname FROM pg_extension WHERE extname = 'btree_gist'"));
        Assert.Equal(
            ["EXCLUDE USING gist (doctor_id WITH =, tstzrange(start_at_utc, end_at_utc, '[)'::text) WITH &&) WHERE (is_active)"],
            await QueryStringsAsync(connection, "SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = 'ex_calendar_entries_doctor_no_overlap' AND contype = 'x'"));
        Assert.Equal(
            ["timestamp with time zone", "timestamp with time zone", "timestamp with time zone", "timestamp with time zone"],
            await QueryStringsAsync(connection, "SELECT data_type FROM information_schema.columns WHERE table_schema = 'booking' AND table_name = 'calendar_entries' AND column_name LIKE '%_at_utc' ORDER BY column_name"));

        // Then Clinic on the same database: both module histories coexist in their own schemas.
        await scope.ServiceProvider.GetRequiredService<ClinicDbContext>().Database.MigrateAsync(Ct);
        Assert.Equal(["booking", "clinic"],
            await QueryStringsAsync(connection, "SELECT schemaname FROM pg_tables WHERE tablename = '__ef_migrations_history' ORDER BY schemaname"));
    }

    [Fact]
    public async Task All_booking_tables_columns_constraints_and_indexes_are_snake_case()
    {
        Database.SkipIfUnavailable();
        await using var connection = await OpenConnectionAsync();

        var names = new List<string>();
        names.AddRange(await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'booking' AND tablename <> '__ef_migrations_history'"));
        names.AddRange(await QueryStringsAsync(connection, "SELECT column_name FROM information_schema.columns WHERE table_schema = 'booking' AND table_name <> '__ef_migrations_history'"));
        names.AddRange(await QueryStringsAsync(connection, "SELECT conname FROM pg_constraint c JOIN pg_class t ON t.oid = c.conrelid WHERE c.connamespace = 'booking'::regnamespace AND t.relname <> '__ef_migrations_history'"));
        names.AddRange(await QueryStringsAsync(connection, "SELECT indexname FROM pg_indexes WHERE schemaname = 'booking' AND tablename <> '__ef_migrations_history'"));

        Assert.True(names.Count > 12, $"Expected many names, found {names.Count}.");
        Assert.All(names, name => Assert.Matches(SnakeCase(), name));
    }

    [Fact]
    public async Task Migration_rolls_back_completely_keeps_btree_gist_for_Clinic_and_reapplies()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var clinic = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
        var booking = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        await clinic.Database.MigrateAsync(Ct);
        await booking.Database.MigrateAsync(Ct);

        await booking.GetService<IMigrator>().MigrateAsync(Microsoft.EntityFrameworkCore.Migrations.Migration.InitialDatabase, cancellationToken: Ct);

        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(Ct);
            Assert.Equal(["__ef_migrations_history"], await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'booking'"));
            Assert.Empty(await QueryStringsAsync(connection, "SELECT conname FROM pg_constraint WHERE conname = 'ex_calendar_entries_doctor_no_overlap'"));
            Assert.Equal(["btree_gist"], await QueryStringsAsync(connection, "SELECT extname FROM pg_extension WHERE extname = 'btree_gist'"));
            Assert.Equal(["ex_doctor_working_hours_no_overlap"], // Clinic's constraint still works
                await QueryStringsAsync(connection, "SELECT conname FROM pg_constraint WHERE conname = 'ex_doctor_working_hours_no_overlap'"));
        }

        await booking.Database.MigrateAsync(Ct);
        Assert.Empty(await booking.Database.GetPendingMigrationsAsync(Ct));
    }

    [Fact]
    public void Booking_model_contains_only_booking_tables()
    {
        Database.SkipIfUnavailable();
        using var scope = Database.CreateScope();
        var model = scope.ServiceProvider.GetRequiredService<BookingDbContext>().Model;

        Assert.All(model.GetEntityTypes(), e => Assert.Equal("booking", e.GetSchema()));
        Assert.Equal(["calendar_entries"], model.GetEntityTypes().Select(e => e.GetTableName()));
    }

    [GeneratedRegex("^[a-z][a-z0-9_]*$")]
    private static partial Regex SnakeCase();
}
