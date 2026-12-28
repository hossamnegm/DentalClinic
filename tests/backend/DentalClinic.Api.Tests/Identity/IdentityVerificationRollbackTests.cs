using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Api.Tests.Identity;

/// <summary>
/// M4b <c>PatientIdentityVerification</c> rollback guard (PR #53 review, finding 5): the schema rollback runs while no
/// in-person confirmation data exists, and is refused, changing nothing, after evidence, a recorded sex, a gate or
/// first-confirmation marker, a mismatch case or an identity revision.
/// </summary>
public sealed class IdentityVerificationRollbackTests(PostgresDatabaseFixture database) : DatabaseTestBase(database)
{
    private const string M4 = "20261206091858_PatientDirectoryFoundation";

    private const string OldInsert =
        "INSERT INTO patients.patients (id, full_name, phone_e164, created_at_utc, updated_at_utc, registered_via) " +
        "VALUES (@id, @name, @phone, @at, @at, 'otp')";

    private const string Revision =
        "INSERT INTO patients.patient_revisions (patient_id, version, action, snapshot, changed_by_staff_id, changed_at_utc) ";

    private const string MismatchCase =
        "INSERT INTO patients.review_cases (id, patient_id, kind, signal, dedupe_key, status, occurrences, opened_at_utc, last_seen_at_utc, version) " +
        "SELECT gen_random_uuid(), id, 'verification_mismatch', 'in_person_mismatch', 'verification_mismatch:' || id, 'open', 1, now(), now(), 1 FROM patients.patients";

    [Theory]
    [InlineData("gate marker", "INSERT INTO patients.identity_markers VALUES ('patient_confirmation_enabled', now(), gen_random_uuid())")]
    [InlineData("first confirmation marker", "INSERT INTO patients.identity_markers VALUES ('first_formal_verification', now(), gen_random_uuid())")]
    [InlineData("recorded sex", Revision + "SELECT id, 2, 'demographics', '{}', gen_random_uuid(), now() FROM patients.patients; " +
        "UPDATE patients.patients SET sex = 'male', version = 2")]
    [InlineData("mismatch case", MismatchCase)]
    [InlineData("identity revision", Revision + "SELECT id, 2, 'identity_rejected', '{}', gen_random_uuid(), now() FROM patients.patients")]
    [InlineData("evidence", "INSERT INTO patients.identity_markers VALUES ('patient_confirmation_enabled', now(), gen_random_uuid()); " + MismatchCase + "; " +
        "INSERT INTO patients.patient_identity_verifications (id, patient_id, patient_version, action, reason_code, actor_staff_id, created_at_utc, review_case_id) " +
        "SELECT gen_random_uuid(), patient_id, 2, 'rejected', 'details_mismatch', gen_random_uuid(), now(), id FROM patients.review_cases; " +
        Revision + "SELECT id, 2, 'identity_rejected', '{}', gen_random_uuid(), now() FROM patients.patients; " +
        "UPDATE patients.patients SET version = 2")]
    public async Task M4b_rolls_back_only_while_no_confirmation_data_exists(string condition, string write)
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PatientsDbContext>();
        var migrator = db.GetService<IMigrator>();
        await db.Database.MigrateAsync(Ct);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await ExecuteAsync(connection, OldInsert, ("id", Guid.CreateVersion7()), ("name", "Rollback Synthetic"), ("phone", "+15550100901"),
            ("at", new DateTime(2029, 1, 1, 8, 0, 0, DateTimeKind.Utc)));

        // Allowed before any incompatible write, and reapplied.
        await migrator.MigrateAsync(M4, cancellationToken: Ct);
        Assert.Equal(["20261213190349_PatientIdentityVerification"], await db.Database.GetPendingMigrationsAsync(Ct));
        await db.Database.MigrateAsync(Ct);

        await ExecuteAsync(connection, write);
        const string state =
            "SELECT concat_ws('|', (SELECT string_agg(concat_ws(':', id, version, sex, identity_status), ',') FROM patients.patients), " +
            "(SELECT count(*) FROM patients.patient_identity_verifications), (SELECT string_agg(marker, ',' ORDER BY marker) FROM patients.identity_markers), " +
            "(SELECT count(*) FROM patients.review_cases), (SELECT count(*) FROM patients.patient_revisions))";
        var before = await QueryStringsAsync(connection, state);

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => migrator.MigrateAsync(M4, cancellationToken: Ct));

        var message = FindPostgresException(refused)?.MessageText ?? refused.Message;
        Assert.True(message.Contains("Cannot roll back PatientIdentityVerification", StringComparison.Ordinal), $"{condition}: {message}");
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
        Assert.Equal(before, await QueryStringsAsync(connection, state));
    }
}
