using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Patients.Operations;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Api.Tests.Identity;

/// <summary>R20 (Issue #41): populated migration, deterministic backfill, old-build inserts, rollback guards.</summary>
public sealed class IdentityMigrationTests(PostgresDatabaseFixture database) : DatabaseTestBase(database)
{
    private const string Before = "20261125142135_StaffPatientRegistration";

    /// <summary>The insert of the EDHR-002A build (public verification), including its rename-on-conflict.</summary>
    private const string OldInsert =
        "INSERT INTO patients.patients (id, full_name, phone_e164, created_at_utc, updated_at_utc, registered_via) " +
        "VALUES (@id, @name, @phone, @at, @at, 'otp') " +
        "ON CONFLICT (phone_e164) DO UPDATE SET full_name = EXCLUDED.full_name, updated_at_utc = EXCLUDED.updated_at_utc";

    private const string Snapshot = "SELECT concat_ws('|', id, full_name, phone_e164, created_at_utc, updated_at_utc, registered_via) FROM patients.patients ORDER BY id";

    private static DateTime At(int day) => new(2029, 1, day, 8, 0, 0, DateTimeKind.Utc);

    private static Task InsertOldAsync(NpgsqlConnection c, Guid id, string name, string phone, DateTime at) =>
        ExecuteAsync(c, OldInsert, ("id", id), ("name", name), ("phone", phone), ("at", at));

    [Fact]
    public async Task Populated_migration_preserves_rows_backfills_in_order_and_rolls_back_only_while_untouched()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PatientsDbContext>();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Before, cancellationToken: Ct);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        var low = Guid.Parse("00000000-0000-7000-8000-000000000001");
        var high = Guid.Parse("00000000-0000-7000-8000-000000000002");
        await InsertOldAsync(connection, Guid.NewGuid(), "Later Synthetic", "+15550100903", At(3));
        await InsertOldAsync(connection, high, "Tie High", "+15550100902", At(1));
        await InsertOldAsync(connection, low, "Tie Low", "+15550100901", At(1));
        var rows = await QueryStringsAsync(connection, Snapshot);

        await db.Database.MigrateAsync(Ct);

        Assert.Equal(rows, await QueryStringsAsync(connection, Snapshot));
        Assert.Equal(["Tie Low:P-0000013", "Tie High:P-0000021", "Later Synthetic:" + await FormatAsync(connection, 3)],
            await QueryStringsAsync(connection, "SELECT full_name || ':' || record_number FROM patients.patients ORDER BY created_at_utc, id"));
        Assert.Equal(["3"], await QueryStringsAsync(connection,
            "SELECT count(*)::text FROM patients.patients p JOIN patients.channel_grants g ON g.patient_id = p.id AND g.phone_e164 = p.phone_e164 " +
            "AND g.granted_at_utc = p.created_at_utc AND g.source = 'legacy_backfill' WHERE p.identity_status = 'unverified' AND p.canonical_patient_id = p.id"));
        Assert.Equal(["P-0005724", "P-12345671"], await QueryStringsAsync(connection,
            "SELECT patients.format_record_number(n) FROM (VALUES (572::bigint), (1234567::bigint)) v(n) ORDER BY n"));

        // Untouched since the backfill: schema rollback and reapply give the same numbers.
        await migrator.MigrateAsync(Before, cancellationToken: Ct);
        Assert.Equal(rows, await QueryStringsAsync(connection, Snapshot));
        await db.Database.MigrateAsync(Ct);
        Assert.Equal(["P-0000013"], await QueryStringsAsync(connection, $"SELECT record_number FROM patients.patients WHERE id = '{low}'"));

        // An EDHR-002A build inserting after the migration: number, contact and grant appear; a rename adds nothing.
        await InsertOldAsync(connection, Guid.NewGuid(), "Rollback Era", "+15550100904", At(5));
        await InsertOldAsync(connection, Guid.NewGuid(), "Renamed By Old Build", "+15550100904", At(6));
        Assert.Equal(["compatibility"], await QueryStringsAsync(connection,
            "SELECT g.source FROM patients.channel_grants g JOIN patients.patients p ON p.id = g.patient_id WHERE p.phone_e164 = '+15550100904'"));
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => migrator.MigrateAsync(Before, cancellationToken: Ct));
        Assert.Contains("Cannot roll back PatientIdentityFoundation", FindPostgresException(refused)?.MessageText, StringComparison.Ordinal);
        // EF rolls back one migration per transaction: the (still empty) EDHR-002C and 002C-V migrations were undone before M2 refused.
        Assert.Equal(["20261206091858_PatientDirectoryFoundation", "20261213190349_PatientIdentityVerification"], await db.Database.GetPendingMigrationsAsync(Ct));
        await db.Database.MigrateAsync(Ct);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
    }

    [Theory]
    [InlineData("phone_sharing_not_activated",
        "INSERT INTO patients.identity_markers VALUES ('phone_sharing_activation', now(), gen_random_uuid())")]
    [InlineData("no_irreversible_identity_write",
        "INSERT INTO patients.identity_markers VALUES ('first_name_correction', now(), gen_random_uuid())")]
    [InlineData("no_irreversible_identity_write",
        "INSERT INTO patients.identity_markers VALUES ('first_formal_verification', now(), gen_random_uuid())")]
    [InlineData("every_record_anchored", "UPDATE patients.patients SET phone_e164 = NULL")]
    [InlineData("one_grant_matching_anchor",
        "UPDATE patients.channel_grants SET revoked_at_utc = granted_at_utc, revoked_by_staff_id = gen_random_uuid(), revoke_reason = 'x'")]
    [InlineData("one_grant_matching_anchor",
        "INSERT INTO patients.channel_grants (id, patient_id, phone_e164, source, granted_at_utc) SELECT gen_random_uuid(), id, '+15550100999', 'otp', now() FROM patients.patients")]
    [InlineData("contact_matches_anchor",
        "INSERT INTO patients.contact_points (id, patient_id, kind, value, belongs_to, is_primary, created_at_utc) " +
        "SELECT gen_random_uuid(), id, 'phone', '+15550100998', 'unknown', false, now() FROM patients.patients")]
    [InlineData("no_quarantined_or_provisional_record", "UPDATE patients.patients SET identity_status = 'quarantined'")]
    [InlineData("no_directory_write",
        "INSERT INTO patients.patient_revisions (patient_id, version, action, snapshot, changed_by_staff_id, changed_at_utc) " +
        "SELECT id, 1, 'registered', '{}', gen_random_uuid(), now() FROM patients.patients")]
    [InlineData("every_proof_expired",
        "WITH c AS (INSERT INTO patients.otp_challenges (id, phone_e164, key_id, code_salt, code_mac, created_at_utc, expires_at_utc, attempt_count, max_attempts) " +
        "VALUES (gen_random_uuid(), '+15550100997', 'k', decode(repeat('00', 16), 'hex'), decode(repeat('00', 32), 'hex'), now(), now() + interval '5 minutes', 0, 3) RETURNING id) " +
        "INSERT INTO patients.management_proofs (id, token_hash, challenge_id, reference_hash, created_at_utc, expires_at_utc) " +
        "SELECT gen_random_uuid(), decode(repeat('01', 32), 'hex'), id, decode(repeat('02', 32), 'hex'), now(), now() + interval '1 hour' FROM c")]
    public async Task Each_application_rollback_condition_fails_on_its_own_violation(string code, string violation)
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PatientsDbContext>().Database.MigrateAsync(Ct);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await InsertOldAsync(connection, Guid.NewGuid(), "Window Synthetic", "+15550100901", At(1));
        var check = scope.ServiceProvider.GetRequiredService<ApplicationRollbackCheck>();
        Assert.All(await check.CheckAsync(Ct), c => Assert.Equal(0, c.Violations));

        await ExecuteAsync(connection, violation);

        Assert.True((await check.CheckAsync(Ct)).Single(c => c.Code == code).Violations > 0);
    }

    private static async Task<string> FormatAsync(NpgsqlConnection connection, long n) =>
        (await QueryStringsAsync(connection, $"SELECT patients.format_record_number({n})")).Single();
}
