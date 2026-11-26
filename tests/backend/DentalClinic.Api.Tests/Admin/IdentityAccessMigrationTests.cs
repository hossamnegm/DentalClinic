using System.Text.RegularExpressions;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.IdentityAccess.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>Applies, rolls back and re-applies the real IdentityAccess migration on brand-new databases.</summary>
public sealed partial class IdentityAccessMigrationTests(PostgresDatabaseFixture database) : DatabaseTestBase(database)
{
    private const string Migration = "20261124115530_InitialIdentityAccessSchema";

    [Fact]
    public async Task Migration_creates_the_identity_access_schema_independently_and_matches_the_model()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();

        Assert.Equal([Migration], await context.Database.GetPendingMigrationsAsync(Ct));
        await context.Database.MigrateAsync(Ct);

        Assert.Empty(await context.Database.GetPendingMigrationsAsync(Ct));
        Assert.False(context.Database.HasPendingModelChanges(), "The EF model has changes not captured in a migration.");
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        Assert.Equal(["__ef_migrations_history", "security_audit_events", "staff_accounts", "staff_sessions"],
            await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'identity_access' ORDER BY tablename"));
        Assert.Empty(await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname IN ('public', 'clinic', 'booking', 'patients')"));
        Assert.Equal(["ix_staff_accounts_username", "ix_staff_sessions_token_hash"],
            await QueryStringsAsync(connection, "SELECT indexname FROM pg_indexes WHERE schemaname = 'identity_access' AND indexdef LIKE 'CREATE UNIQUE%' AND indexname LIKE 'ix_%' ORDER BY indexname"));
        Assert.Equal(0, await CountRowsAsync(connection, "identity_access.staff_accounts")); // no seed, no default account
    }

    [Theory]
    [InlineData("INSERT INTO identity_access.staff_accounts VALUES (gen_random_uuid(), 'Upper.Case', 'X', '', 'clinic_admin', true, 's', 0, NULL, NULL, now(), now())", "ck_staff_accounts_username_format")]
    [InlineData("INSERT INTO identity_access.staff_accounts VALUES (gen_random_uuid(), 'owner', 'X', '', 'super_admin', true, 's', 0, NULL, NULL, now(), now())", "ck_staff_accounts_role")]
    [InlineData("INSERT INTO identity_access.staff_accounts VALUES (gen_random_uuid(), 'owner', 'X', 'plaintext', 'clinic_admin', true, 's', 0, NULL, NULL, now(), now())", "ck_staff_accounts_password_hash")]
    [InlineData("INSERT INTO identity_access.staff_accounts VALUES (gen_random_uuid(), 'owner', '  ', '', 'clinic_admin', true, 's', 0, NULL, NULL, now(), now())", "ck_staff_accounts_display_name")]
    [InlineData("INSERT INTO identity_access.security_audit_events VALUES (gen_random_uuid(), 'password_was_hunter2', NULL, NULL, now())", "ck_security_audit_events_type")]
    public async Task Database_constraints_reject_invalid_rows_even_when_the_application_is_bypassed(string sql, string constraint)
    {
        await ArrangeEmptyDatabaseAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(sql));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(constraint, error.ConstraintName);
    }

    [Fact]
    public async Task Usernames_are_unique_and_sessions_need_a_32_byte_hash_of_an_existing_account()
    {
        await ArrangeEmptyDatabaseAsync();
        const string insert = "INSERT INTO identity_access.staff_accounts VALUES (@id, 'owner', 'X', '', 'clinic_admin', true, 's', 0, NULL, NULL, now(), now())";
        var account = Guid.CreateVersion7();
        await ExecuteAsync(insert, ("id", account));

        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(insert, ("id", Guid.CreateVersion7())));
        var shortHash = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            "INSERT INTO identity_access.staff_sessions VALUES (gen_random_uuid(), @a, @h, 's', now(), now(), now() + interval '1 hour', now() + interval '2 hours', NULL, NULL)",
            ("a", account), ("h", new byte[16])));
        var orphan = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            "INSERT INTO identity_access.staff_sessions VALUES (gen_random_uuid(), gen_random_uuid(), @h, 's', now(), now(), now() + interval '1 hour', now() + interval '2 hours', NULL, NULL)",
            ("h", new byte[32])));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
        Assert.Equal("ck_staff_sessions_token_hash_length", shortHash.ConstraintName);
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, orphan.SqlState);
    }

    [Fact]
    public async Task All_identity_access_names_are_snake_case()
    {
        Database.SkipIfUnavailable();
        await using var connection = await OpenConnectionAsync();

        var names = new List<string>();
        names.AddRange(await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'identity_access' AND tablename <> '__ef_migrations_history'"));
        names.AddRange(await QueryStringsAsync(connection, "SELECT column_name FROM information_schema.columns WHERE table_schema = 'identity_access' AND table_name <> '__ef_migrations_history'"));
        names.AddRange(await QueryStringsAsync(connection, "SELECT conname FROM pg_constraint c JOIN pg_class t ON t.oid = c.conrelid WHERE c.connamespace = 'identity_access'::regnamespace AND t.relname <> '__ef_migrations_history'"));
        names.AddRange(await QueryStringsAsync(connection, "SELECT indexname FROM pg_indexes WHERE schemaname = 'identity_access' AND tablename <> '__ef_migrations_history'"));

        Assert.True(names.Count > 20, $"Expected many names, found {names.Count}.");
        Assert.All(names, name => Assert.Matches(SnakeCase(), name));
    }

    [Fact]
    public async Task Migration_rolls_back_completely_without_touching_other_modules_and_reapplies()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        await scope.ServiceProvider.GetRequiredService<DentalClinic.Modules.Booking.Persistence.BookingDbContext>().Database.MigrateAsync(Ct);
        await identity.Database.MigrateAsync(Ct);

        await identity.GetService<IMigrator>().MigrateAsync(Microsoft.EntityFrameworkCore.Migrations.Migration.InitialDatabase, cancellationToken: Ct);

        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(Ct);
            Assert.Equal(["__ef_migrations_history"], await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'identity_access'"));
            Assert.Equal(["__ef_migrations_history", "admin_operations", "appointment_history", "appointments", "booking_policy", "booking_policy_history", "calendar_block_history", "calendar_blocks", "calendar_entries", "idempotency_records", "outbox_messages", "patient_operations", "staff_bookings"],
                await QueryStringsAsync(connection, "SELECT tablename FROM pg_tables WHERE schemaname = 'booking' ORDER BY tablename"));
        }

        await identity.Database.MigrateAsync(Ct);
        Assert.Empty(await identity.Database.GetPendingMigrationsAsync(Ct));
        Assert.False(identity.Database.HasPendingModelChanges());
    }

    private static async Task<long> CountRowsAsync(NpgsqlConnection connection, string table)
    {
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {table}", connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    [GeneratedRegex("^[a-z][a-z0-9_]*$")]
    private static partial Regex SnakeCase();
}
