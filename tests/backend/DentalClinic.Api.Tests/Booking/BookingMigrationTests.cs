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
    private const string SecondMigration = "20261124074227_AddAppointmentsIdempotencyOutbox";
    private const string ThirdMigration = "20261124190044_AppointmentLifecycle";
    private const string FourthMigration = "20261125093951_ManualCalendarBlocks";
    private const string FifthMigration = "20261125122733_PatientSelfService";
    private const string SixthMigration = "20261125142452_StaffBooking";
    private const string SeventhMigration = "20261126095722_BookingSettings";
    private const string EighthMigration = "20261126154444_AppointmentOperations";
    private const string NinthMigration = "20261201092926_AppointmentSubjects";

    [Fact]
    public async Task Migration_creates_the_booking_schema_on_a_clean_database_independently_of_Clinic()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<BookingDbContext>();

        // Booking first, on a database where the Clinic migration has not run: no ordering dependency.
        Assert.Equal([Migration, SecondMigration, ThirdMigration, FourthMigration, FifthMigration, SixthMigration, SeventhMigration, EighthMigration, NinthMigration], await context.Database.GetPendingMigrationsAsync(Ct));
        await context.Database.MigrateAsync(Ct);

        Assert.Empty(await context.Database.GetPendingMigrationsAsync(Ct));
        Assert.Equal([Migration, SecondMigration, ThirdMigration, FourthMigration, FifthMigration, SixthMigration, SeventhMigration, EighthMigration, NinthMigration], await context.Database.GetAppliedMigrationsAsync(Ct));
        Assert.False(context.Database.HasPendingModelChanges(), "The EF model has changes not captured in a migration.");

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        Assert.Equal(["__ef_migrations_history", "admin_operations", "appointment_history", "appointment_subjects", "appointments","booking_policy", "booking_policy_history", "calendar_block_history", "calendar_blocks", "calendar_entries", "idempotency_records", "outbox_messages", "patient_operations", "staff_bookings"],
            await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'booking' ORDER BY tablename"));
        Assert.Empty(await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname IN ('public', 'clinic', 'patients')"));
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
            Assert.Empty(await QueryStringsAsync(connection, "SELECT conname FROM pg_constraint WHERE connamespace = 'booking'::regnamespace AND conname LIKE 'fk_%'"));
            Assert.Empty(await QueryStringsAsync(connection, "SELECT conname FROM pg_constraint WHERE conname = 'ex_calendar_entries_doctor_no_overlap'"));
            Assert.Equal(["btree_gist"], await QueryStringsAsync(connection, "SELECT extname FROM pg_extension WHERE extname = 'btree_gist'"));
            Assert.Equal(["ex_doctor_working_hours_no_overlap"], // Clinic's constraint still works
                await QueryStringsAsync(connection, "SELECT conname FROM pg_constraint WHERE conname = 'ex_doctor_working_hours_no_overlap'"));
        }

        await booking.Database.MigrateAsync(Ct);
        Assert.Empty(await booking.Database.GetPendingMigrationsAsync(Ct));
    }

    [Fact]
    public async Task Rolling_back_the_MVP004_migration_keeps_the_MVP003_calendar_and_its_rows()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var booking = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        await booking.Database.MigrateAsync(Ct);
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(Ct);
            await ExecuteAsync(connection,
                "INSERT INTO booking.calendar_entries VALUES (@id, @d, 'block', '2030-01-07T09:00Z', '2030-01-07T10:00Z', true, now(), now())",
                ("id", Guid.CreateVersion7()), ("d", Guid.CreateVersion7()));
        }

        await booking.GetService<IMigrator>().MigrateAsync(Migration, cancellationToken: Ct);

        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(Ct);
            Assert.Equal(["__ef_migrations_history", "calendar_entries"],
                await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'booking' ORDER BY tablename"));
            Assert.Equal(["1"], await QueryStringsAsync(connection, "SELECT count(*)::text FROM booking.calendar_entries"));
        }

        await booking.Database.MigrateAsync(Ct);
        Assert.Empty(await booking.Database.GetPendingMigrationsAsync(Ct));
    }

    [Fact]
    public async Task Rolling_back_the_lifecycle_migration_is_refused_once_staff_changes_exist_and_keeps_all_data()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var booking = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        await booking.Database.MigrateAsync(Ct);
        var entry = Guid.CreateVersion7();
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(Ct);
            await ExecuteAsync(connection,
                "INSERT INTO booking.calendar_entries VALUES (@e, @d, 'appointment', '2030-01-07T09:00Z', '2030-01-07T09:45Z', false, now(), now())",
                ("e", entry), ("d", Guid.CreateVersion7()));
            await ExecuteAsync(connection,
                "INSERT INTO booking.appointments (id, reference, patient_id, verification_proof_id, doctor_id, service_id, calendar_entry_id, status, start_at_utc, end_at_utc, duration_minutes, buffer_minutes, time_zone_id, created_at_utc, updated_at_utc, version) " +
                "VALUES (@id, 'DC-AAAAA-BBBBB', @p, @v, @d, @s, @e, 'cancelled', '2030-01-07T09:00Z', '2030-01-07T09:45Z', 30, 15, 'Africa/Cairo', now(), now(), 2)",
                ("id", Guid.CreateVersion7()), ("p", Guid.CreateVersion7()), ("v", Guid.CreateVersion7()), ("d", Guid.CreateVersion7()), ("s", Guid.CreateVersion7()), ("e", entry));
        }

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => booking.GetService<IMigrator>().MigrateAsync(SecondMigration, cancellationToken: Ct));

        Assert.Contains("Cannot roll back AppointmentLifecycle", FindPostgresException(refused)?.MessageText ?? refused.Message, StringComparison.Ordinal);
        // The later (empty) migrations rolled back first; the lifecycle migration itself stays applied.
        Assert.Equal([FourthMigration, FifthMigration, SixthMigration, SeventhMigration, EighthMigration, NinthMigration], await booking.Database.GetPendingMigrationsAsync(Ct));
        await using var check = new NpgsqlConnection(connectionString);
        await check.OpenAsync(Ct);
        Assert.Equal(["cancelled|2"], await QueryStringsAsync(check, "SELECT status || '|' || version FROM booking.appointments"));
    }

    [Fact]
    public async Task The_manual_blocks_migration_rolls_back_on_an_empty_database_reapplies_and_is_refused_once_a_block_exists()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var booking = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        await booking.Database.MigrateAsync(Ct);

        await booking.GetService<IMigrator>().MigrateAsync(ThirdMigration, cancellationToken: Ct); // down on empty data
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(Ct);
            Assert.Empty(await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'booking' AND tablename LIKE 'calendar_block%'"));
            Assert.Empty(await QueryStringsAsync(connection, "SELECT proname FROM pg_proc WHERE proname LIKE 'calendar_block%'"));
        }

        await booking.Database.MigrateAsync(Ct); // reapply
        Assert.Equal([Migration, SecondMigration, ThirdMigration, FourthMigration, FifthMigration, SixthMigration, SeventhMigration, EighthMigration, NinthMigration], await booking.Database.GetAppliedMigrationsAsync(Ct));
        var entry = Guid.CreateVersion7();
        var doctor = Guid.CreateVersion7();
        var block = Guid.CreateVersion7();
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(Ct);
            await ExecuteAsync(connection,
                "INSERT INTO booking.calendar_entries VALUES (@e, @d, 'block', '2030-01-07T09:00Z', '2030-01-07T10:00Z', true, now(), now())", ("e", entry), ("d", doctor));
            await ExecuteAsync(connection,
                "INSERT INTO booking.calendar_blocks (id, calendar_entry_id, doctor_id, reason, time_zone_id, created_by_staff_id, idempotency_key, request_fingerprint, created_at_utc, version) " +
                "VALUES (@b, @e, @d, 'Training', 'Africa/Cairo', @s, 'key-0123456789abcdef', decode(repeat('00', 32), 'hex'), now(), 1)",
                ("b", block), ("e", entry), ("d", doctor), ("s", Guid.CreateVersion7()));
            await ExecuteAsync(connection,
                "INSERT INTO booking.calendar_block_history VALUES (@h, @b, 'created', @s, 1, now())", ("h", Guid.CreateVersion7()), ("b", block), ("s", Guid.CreateVersion7()));

            // Metadata can only point at a block entry of the same doctor; history is append-only.
            var wrongDoctor = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "UPDATE booking.calendar_blocks SET doctor_id = @d", ("d", Guid.CreateVersion7())));
            Assert.Equal(PostgresErrorCodes.CheckViolation, wrongDoctor.SqlState);
            var rewrite = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "DELETE FROM booking.calendar_block_history"));
            Assert.Equal(PostgresErrorCodes.RestrictViolation, rewrite.SqlState);
        }

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => booking.GetService<IMigrator>().MigrateAsync(ThirdMigration, cancellationToken: Ct));

        Assert.Contains("Cannot roll back ManualCalendarBlocks", FindPostgresException(refused)?.MessageText ?? refused.Message, StringComparison.Ordinal);
        Assert.Equal([FifthMigration, SixthMigration, SeventhMigration, EighthMigration, NinthMigration], await booking.Database.GetPendingMigrationsAsync(Ct)); // only the empty later migrations rolled back
        await using var check = new NpgsqlConnection(connectionString);
        await check.OpenAsync(Ct);
        Assert.Equal(["1"], await QueryStringsAsync(check, "SELECT count(*)::text FROM booking.calendar_blocks"));
    }

    [Fact]
    public void Booking_model_contains_only_booking_tables()
    {
        Database.SkipIfUnavailable();
        using var scope = Database.CreateScope();
        var model = scope.ServiceProvider.GetRequiredService<BookingDbContext>().Model;

        Assert.All(model.GetEntityTypes(), e => Assert.Equal("booking", e.GetSchema()));
        Assert.Equal(
            ["admin_operations", "appointment_history", "appointment_subjects", "appointments", "booking_policy", "booking_policy_history", "calendar_block_history", "calendar_blocks", "calendar_entries", "idempotency_records", "outbox_messages", "patient_operations", "staff_bookings"],
            model.GetEntityTypes().Select(e => e.GetTableName()).Order(StringComparer.Ordinal));
    }

    [GeneratedRegex("^[a-z][a-z0-9_]*$")]
    private static partial Regex SnakeCase();
}
