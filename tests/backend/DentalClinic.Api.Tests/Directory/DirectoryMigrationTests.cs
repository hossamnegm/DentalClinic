using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Api.Tests.PatientDirectory;

/// <summary>
/// EDHR-002C M4 <c>PatientDirectoryFoundation</c> on a populated synthetic database (Issue #47): additive, ids, numbers,
/// names, grants and proofs preserved; search key; database rules; rollback only while no directory evidence exists.
/// </summary>
public sealed class DirectoryMigrationTests(PostgresDatabaseFixture database) : DatabaseTestBase(database)
{
    private const string M2 = "20261201092631_PatientIdentityFoundation";

    private const string OldInsert =
        "INSERT INTO patients.patients (id, full_name, phone_e164, created_at_utc, updated_at_utc, registered_via) " +
        "VALUES (@id, @name, @phone, @at, @at, 'otp')";

    private const string Snapshot =
        "SELECT concat_ws('|', id, record_number, full_name, phone_e164, identity_status, canonical_patient_id, version, created_at_utc) " +
        "FROM patients.patients ORDER BY id";

    private const string Evidence =
        "SELECT concat_ws('|', (SELECT count(*) FROM patients.channel_grants), (SELECT count(*) FROM patients.contact_points), " +
        "(SELECT count(*) FROM patients.patient_name_revisions), (SELECT count(*) FROM patients.review_cases))";

    private static async Task<(ServiceProvider Services, NpgsqlConnection Connection, PatientsDbContext Db, IMigrator Migrator)> ArrangeAsync(
        PostgresDatabaseFixture database)
    {
        var connectionString = await database.CreateDatabaseAsync();
        var services = PostgresDatabaseFixture.BuildServices(connectionString);
        var db = services.CreateScope().ServiceProvider.GetRequiredService<PatientsDbContext>();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(M2, cancellationToken: Ct);
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        return (services, connection, db, migrator);
    }

    [Fact]
    public async Task Populated_upgrade_is_additive_normalizes_search_and_rolls_back_only_while_no_directory_data_exists()
    {
        Database.SkipIfUnavailable();
        var (services, connection, db, migrator) = await ArrangeAsync(Database);
        await using var _ = services;
        await using var __ = connection;
        await ExecuteAsync(connection, OldInsert, ("id", Guid.NewGuid()), ("name", "أحمد  مُحَمَّد"), ("phone", "+15550100901"),
            ("at", new DateTime(2029, 1, 1, 8, 0, 0, DateTimeKind.Utc)));
        await ExecuteAsync(connection, OldInsert, ("id", Guid.NewGuid()), ("name", "Synthetic Person"), ("phone", "+15550100902"),
            ("at", new DateTime(2029, 1, 2, 8, 0, 0, DateTimeKind.Utc)));
        var rows = await QueryStringsAsync(connection, Snapshot);
        var evidence = await QueryStringsAsync(connection, Evidence);

        await db.Database.MigrateAsync(Ct);

        Assert.Equal(rows, await QueryStringsAsync(connection, Snapshot));
        Assert.Equal(evidence, await QueryStringsAsync(connection, Evidence));
        Assert.Equal(["2"], await QueryStringsAsync(connection,
            "SELECT count(*)::text FROM patients.patients WHERE record_status = 'active' AND date_of_birth IS NULL AND email IS NULL AND address IS NULL"));
        // Search key only: hamza forms, diacritics and double spaces fold; the stored name is untouched.
        Assert.Equal(["احمد محمد|أحمد  مُحَمَّد", "synthetic person|Synthetic Person"], await QueryStringsAsync(connection,
            "SELECT search_name || '|' || full_name FROM patients.patients ORDER BY created_at_utc"));
        Assert.Equal(["مدرسه علي"], await QueryStringsAsync(connection, "SELECT patients.search_normalize('مـدرسة  علىٰ')"));

        // Untouched: the schema rollback is allowed and reapplies cleanly.
        await migrator.MigrateAsync(M2, cancellationToken: Ct);
        Assert.Equal(rows, await QueryStringsAsync(connection, Snapshot));
        await db.Database.MigrateAsync(Ct);

        // Any directory evidence closes it.
        var id = Guid.Parse((await QueryStringsAsync(connection, "SELECT id::text FROM patients.patients ORDER BY created_at_utc LIMIT 1")).Single());
        await ExecuteAsync(connection,
            "INSERT INTO patients.patient_revisions (patient_id, version, action, snapshot, changed_by_staff_id, changed_at_utc) " +
            "VALUES (@id, 2, 'demographics', '{}', gen_random_uuid(), now())", ("id", id));
        await ExecuteAsync(connection,
            "UPDATE patients.patients SET date_of_birth = DATE '1990-02-03', dob_precision = 'exact', version = 2 WHERE id = @id", ("id", id));
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => migrator.MigrateAsync(M2, cancellationToken: Ct));
        Assert.Contains("Cannot roll back PatientDirectoryFoundation", FindPostgresException(refused)?.MessageText, StringComparison.Ordinal);
        // EF rolls back one migration per transaction: the (still empty) EDHR-002C-V migration was undone before M3 refused.
        Assert.Equal(["20261213190349_PatientIdentityVerification"], await db.Database.GetPendingMigrationsAsync(Ct));
        await db.Database.MigrateAsync(Ct);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
    }

    [Fact]
    public async Task The_database_refuses_unevidenced_changes_merged_edits_rows_under_a_merged_record_and_verified_status()
    {
        Database.SkipIfUnavailable();
        var (services, connection, db, _) = await ArrangeAsync(Database);
        await using var __ = services;
        await using var ___ = connection;
        await db.Database.MigrateAsync(Ct);
        var source = Guid.CreateVersion7();
        var target = Guid.CreateVersion7();
        var at = new DateTime(2029, 1, 1, 8, 0, 0, DateTimeKind.Utc);
        await ExecuteAsync(connection, OldInsert, ("id", source), ("name", "Source Synthetic"), ("phone", "+15550100901"), ("at", at));
        await ExecuteAsync(connection, OldInsert, ("id", target), ("name", "Target Synthetic"), ("phone", "+15550100902"), ("at", at));

        // No demographic or status change without its revision; no canonical move outside a merge; no verified status without evidence.
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync(connection,
            "UPDATE patients.patients SET email = 'a@example.invalid', version = version + 1 WHERE id = @id", ("id", source)));
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync(connection,
            "UPDATE patients.patients SET record_status = 'archived', version = version + 1 WHERE id = @id", ("id", source)));
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync(connection,
            "UPDATE patients.patients SET canonical_patient_id = @t WHERE id = @id", ("id", source), ("t", target)));
        await AssertRejectedAsync("23514", "ck_patients_verification", () => ExecuteAsync(connection,
            "UPDATE patients.patients SET identity_status = 'verified' WHERE id = @id", ("id", source)));
        await AssertRejectedAsync("23514", "ck_patients_dob", () => ExecuteAsync(connection,
            "INSERT INTO patients.patients (id, full_name, created_at_utc, updated_at_utc, registered_via, date_of_birth, dob_precision) " +
            "VALUES (gen_random_uuid(), 'Old Synthetic', now(), now(), 'otp', DATE '1899-12-31', 'exact')"));
        await AssertRejectedAsync("23514", "ck_patients_dob", () => ExecuteAsync(connection,
            "INSERT INTO patients.patients (id, full_name, created_at_utc, updated_at_utc, registered_via, date_of_birth) " +
            "VALUES (gen_random_uuid(), 'No Precision', now(), now(), 'otp', DATE '1990-01-01')"));

        // A merge with its evidence; then the source is frozen and nothing new attaches to it.
        var merge = Guid.CreateVersion7();
        await ExecuteAsync(connection,
            "INSERT INTO patients.patient_merges (id, source_patient_id, target_patient_id, source_status_before, reason, merged_by_staff_id, merged_at_utc) " +
            "VALUES (@m, @s, @t, 'active', 'Synthetic duplicate', gen_random_uuid(), now()); " +
            "INSERT INTO patients.patient_merge_members VALUES (@m, @s); " +
            "INSERT INTO patients.patient_revisions (patient_id, version, action, snapshot, changed_by_staff_id, changed_at_utc) " +
            "VALUES (@s, 2, 'merged_away', '{}', gen_random_uuid(), now()); " +
            "UPDATE patients.patients SET record_status = 'merged', canonical_patient_id = @t, version = 2 WHERE id = @s",
            ("m", merge), ("s", source), ("t", target));
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync(connection,
            "UPDATE patients.patients SET full_name = 'Edited Synthetic' WHERE id = @id", ("id", source)));
        await AssertRejectedAsync("23514", "ck_not_merged_record", () => ExecuteAsync(connection,
            "INSERT INTO patients.contact_points (id, patient_id, kind, value, belongs_to, is_primary, created_at_utc) " +
            "VALUES (gen_random_uuid(), @id, 'phone', '+15550100903', 'unknown', false, now())", ("id", source)));
        await AssertRejectedAsync("23514", "ck_not_merged_record", () => ExecuteAsync(connection,
            "INSERT INTO patients.channel_grants (id, patient_id, phone_e164, source, granted_at_utc) VALUES (gen_random_uuid(), @id, '+15550100903', 'otp', now())",
            ("id", source)));
        await AssertRejectedAsync("23514", "ck_not_merged_record", () => ExecuteAsync(connection,
            "INSERT INTO patients.patient_relationships (id, patient_id, kind, related_patient_id, is_primary, created_at_utc, created_by_staff_id) " +
            "VALUES (gen_random_uuid(), @t, 'sibling', @s, false, now(), gen_random_uuid())", ("t", target), ("s", source)));
        await AssertRejectedAsync("23505", "ux_patient_merges_active_source", () => ExecuteAsync(connection,
            "INSERT INTO patients.patient_merges (id, source_patient_id, target_patient_id, source_status_before, reason, merged_by_staff_id, merged_at_utc) " +
            "VALUES (gen_random_uuid(), @s, @t, 'active', 'again', gen_random_uuid(), now())", ("s", source), ("t", target)));

        // History and merge evidence are immutable (one reversal aside); relationships refuse self links.
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync(connection, "UPDATE patients.patient_revisions SET reason = 'rewritten'"));
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync(connection, "DELETE FROM patients.patient_merge_members"));
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync(connection, "UPDATE patients.patient_merges SET reason = 'rewritten'"));
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync(connection, "TRUNCATE patients.patient_revisions CASCADE"));
        await AssertRejectedAsync("23514", "ck_patient_relationships_not_self", () => ExecuteAsync(connection,
            "INSERT INTO patients.patient_relationships (id, patient_id, kind, related_patient_id, is_primary, created_at_utc, created_by_staff_id) " +
            "VALUES (gen_random_uuid(), @t, 'sibling', @t, false, now(), gen_random_uuid())", ("t", target)));
        await AssertRejectedAsync("23514", "ck_patient_relationships_party", () => ExecuteAsync(connection,
            "INSERT INTO patients.patient_relationships (id, patient_id, kind, is_primary, created_at_utc, created_by_staff_id) " +
            "VALUES (gen_random_uuid(), @t, 'emergency', false, now(), gen_random_uuid())", ("t", target)));
        await AssertRejectedAsync("23514", "ck_patient_merges_reversal", () => ExecuteAsync(connection,
            "UPDATE patients.patient_merges SET reversed_at_utc = now(), reversed_by_staff_id = gen_random_uuid() WHERE id = @m", ("m", merge)));
        Assert.Equal(1, await ExecuteAsync(connection,
            "UPDATE patients.patient_merges SET reversed_at_utc = now(), reversed_by_staff_id = gen_random_uuid(), reversal_reason = 'Synthetic reversal' WHERE id = @m",
            ("m", merge)));
    }
}
