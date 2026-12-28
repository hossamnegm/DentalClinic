using System.Net;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.Clinic.Persistence;
using DentalClinic.Modules.IdentityAccess.Persistence;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Api.Tests.Identity;

/// <summary>
/// AC-VMIG-01 (Issue #49) on synthetic data, with pg_dump / pg_restore run inside the PostgreSQL container: (1) a database
/// holding confirmation data survives backup and restore; (2) a populated database at the M4 boundary is backed up,
/// restored into a separate database and upgraded to M4b there, keeping every existing row, with the gate off and the
/// guarded rollback.
/// </summary>
public sealed class IdentityBackupRestoreTests(PostgresDatabaseFixture database) : ConfirmationTestBase(database)
{
    private const string M4 = "20261206091858_PatientDirectoryFoundation";
    private const string M4b = "20261213190349_PatientIdentityVerification";

    /// <summary>The insert of an earlier build (as in the M2/M4 migration tests).</summary>
    private const string OldInsert =
        "INSERT INTO patients.patients (id, full_name, phone_e164, created_at_utc, updated_at_utc, registered_via) " +
        "VALUES (@id, @name, @phone, @at, @at, 'otp')";

    /// <summary>Per patient: everything the upgrade must keep (M4 columns).</summary>
    private const string IdentityRows =
        "SELECT concat_ws('|', id, record_number, version, identity_status, record_status, coalesce(date_of_birth::text, '-'), " +
        "coalesce(dob_precision, '-'), full_name, canonical_patient_id) FROM patients.patients ORDER BY id";

    /// <summary>
    /// The patients schema as the catalog describes it. A restore re-prints CHECK expressions (<c>ANY ((ARRAY['a'::character
    /// varying])::text[])</c> becomes <c>ANY (ARRAY[('a'::character varying)::text])</c>), so definitions are compared with
    /// casts, parentheses and whitespace folded away; function bodies with whitespace folded.
    /// </summary>
    private static readonly string PatientsSchema =
        $"SELECT 'col ' || table_name || '.' || column_name || ' ' || data_type || ' ' || coalesce(character_maximum_length::text, '') || ' ' || is_nullable || ' ' || {Fold("coalesce(column_default, '')")} " +
        "FROM information_schema.columns WHERE table_schema = 'patients' " +
        $"UNION ALL SELECT 'con ' || conrelid::regclass::text || ' ' || conname || ' ' || {Fold("pg_get_constraintdef(oid)")} FROM pg_constraint WHERE connamespace = 'patients'::regnamespace " +
        $"UNION ALL SELECT 'idx ' || {Fold("indexdef")} FROM pg_indexes WHERE schemaname = 'patients' " +
        $"UNION ALL SELECT 'trg ' || {Fold("pg_get_triggerdef(t.oid)")} FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid WHERE c.relnamespace = 'patients'::regnamespace AND NOT t.tgisinternal " +
        "UNION ALL SELECT 'fn ' || p.proname || '(' || pg_get_function_identity_arguments(p.oid) || ') ' || md5(regexp_replace(p.prosrc, '\\s+', ' ', 'g')) FROM pg_proc p WHERE p.pronamespace = 'patients'::regnamespace " +
        "ORDER BY 1";

    private static string Fold(string sql) => $"regexp_replace(regexp_replace({sql}, '::(character varying|text\\[\\]|text)', '', 'g'), '[()\\s]', '', 'g')";

    [Fact]
    public async Task AC_VMIG_01_backup_restore_and_verify_preserves_all_confirmation_data()
    {
        Database.SkipIfUnavailable();
        SkipIfDockerUnavailable();

        // ── 1. Seed source DB via the API ──────────────────────────────────────
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);

        var confirmed = await RecordAsync(doctor, 2, "Backup Confirmed Synthetic");
        var rejected = await RecordAsync(doctor, 3, "Backup Rejected Synthetic");
        var revoked = await RecordAsync(doctor, 4, "Backup Revoked Synthetic");

        AssertCode(await ConfirmAsync(doctor, confirmed, Confirmed(1, "Backup Confirmed Synthetic")), HttpStatusCode.OK);
        AssertCode(await RejectAsync(doctor, rejected, 1, note: "Synthetic: looks different"), HttpStatusCode.OK);
        AssertCode(await ConfirmAsync(doctor, revoked, Confirmed(1, "Backup Revoked Synthetic")), HttpStatusCode.OK);
        AssertCode(await RevokeConfirmationAsync(doctor, revoked, 2), HttpStatusCode.OK);
        AssertCode(await CorrectAsync(doctor, confirmed, 2, "1991-05-10", "Backup Confirmed Synthetic"), HttpStatusCode.OK);

        var sourcePatients = await ScalarAsync("SELECT count(*) FROM patients.patients");
        var sourceEvents = await ScalarAsync("SELECT count(*) FROM patients.patient_identity_verifications");
        var sourceRevisions = await ScalarAsync("SELECT count(*) FROM patients.patient_revisions");
        var sourcePatientChecksum = string.Join("|", await RowsAsync(
            "SELECT md5(concat_ws('|', id, full_name, date_of_birth, dob_precision, sex, identity_status, current_verification_id::text)) " +
            "FROM patients.patients ORDER BY id"));
        var sourceEventChecksum = string.Join("|", await RowsAsync(
            "SELECT md5(concat_ws('|', id, patient_id, patient_version::text, action, coalesce(method,''), " +
            "in_person_confirmed::text, coalesce(full_name,''), coalesce(date_of_birth::text,''), coalesce(dob_precision,''), " +
            "coalesce(sex,''), coalesce(reason_code,''), coalesce(review_case_id::text,''), actor_staff_id::text)) " +
            "FROM patients.patient_identity_verifications ORDER BY id"));

        Assert.Equal(3L, sourcePatients);
        Assert.True(sourceEvents >= 4L, $"expected ≥4 events, got {sourceEvents}");

        // ── 2. pg_dump (via docker exec) ──────────────────────────────────────
        var cs = new NpgsqlConnectionStringBuilder(Database.ConnectionString);
        var containerDumpPath = $"/tmp/vmig01_{Guid.NewGuid():N}.dump";
        var containerName = GetContainerName(cs);
        try
        {
            DockerExec(containerName, $"pg_dump -U {cs.Username} -Fc -f {containerDumpPath} {cs.Database}");

            // ── 3. Create a fresh DB and restore ──────────────────────────────
            var restoreCs = await Database.CreateDatabaseAsync();
            var restoreBuilder = new NpgsqlConnectionStringBuilder(restoreCs);
            DockerExec(containerName, $"pg_restore -U {restoreBuilder.Username} -d {restoreBuilder.Database} {containerDumpPath}");

            // ── 4. Verify no pending migrations ───────────────────────────────
            await using var services = PostgresDatabaseFixture.BuildServices(restoreCs);
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PatientsDbContext>();
            var pending = await db.Database.GetPendingMigrationsAsync(Ct);
            Assert.Empty(pending);

            // ── 5. Compare row counts and checksums ───────────────────────────
            await using var conn = new NpgsqlConnection(restoreCs);
            await conn.OpenAsync(Ct);

            Assert.Equal(sourcePatients, long.Parse((await QueryStringsAsync(conn, "SELECT count(*)::text FROM patients.patients")).Single()));
            Assert.Equal(sourceEvents, long.Parse((await QueryStringsAsync(conn, "SELECT count(*)::text FROM patients.patient_identity_verifications")).Single()));
            Assert.Equal(sourceRevisions, long.Parse((await QueryStringsAsync(conn, "SELECT count(*)::text FROM patients.patient_revisions")).Single()));

            var restorePatientChecksum = string.Join("|", await QueryStringsAsync(conn,
                "SELECT md5(concat_ws('|', id, full_name, date_of_birth, dob_precision, sex, identity_status, current_verification_id::text)) " +
                "FROM patients.patients ORDER BY id"));
            Assert.Equal(sourcePatientChecksum, restorePatientChecksum);

            var restoreEventChecksum = string.Join("|", await QueryStringsAsync(conn,
                "SELECT md5(concat_ws('|', id, patient_id, patient_version::text, action, coalesce(method,''), " +
                "in_person_confirmed::text, coalesce(full_name,''), coalesce(date_of_birth::text,''), coalesce(dob_precision,''), " +
                "coalesce(sex,''), coalesce(reason_code,''), coalesce(review_case_id::text,''), actor_staff_id::text)) " +
                "FROM patients.patient_identity_verifications ORDER BY id"));
            Assert.Equal(sourceEventChecksum, restoreEventChecksum);

            // CHECK constraints hold in restored DB.
            Assert.Equal("0", (await QueryStringsAsync(conn,
                "SELECT count(*)::text FROM patients.patients WHERE (identity_status = 'verified') <> (current_verification_id IS NOT NULL)")).Single());
            Assert.Equal("0", (await QueryStringsAsync(conn,
                "SELECT count(*)::text FROM patients.patients WHERE identity_status = 'verified' AND (date_of_birth IS NULL OR dob_precision <> 'exact' OR sex IS NULL)")).Single());
        }
        finally
        {
            DockerExec(containerName, $"rm -f {containerDumpPath}");
        }
    }

    [Fact]
    public async Task AC_VMIG_01_populated_M4_database_backed_up_restored_and_upgraded_to_M4b_keeps_every_row()
    {
        Database.SkipIfUnavailable();
        SkipIfDockerUnavailable();

        // ── 1. Legacy data through the pre-V-1 endpoints only: no sex, gate never opened ──────────────────
        await using var world = await ArrangeAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var exact = await RecordAsync(reception, 1, "Legacy Exact Synthetic", sex: null);
        var unknownDob = await RecordAsync(reception, 2, "Legacy Unknown Synthetic", dob: null, sex: null);
        var estimatedDob = await RecordAsync(reception, 3, "Legacy Estimated Synthetic", precision: "estimated", sex: null);
        var quarantined = await RecordAsync(reception, 4, "Legacy Quarantined Synthetic", sex: null);
        AssertCode(await WriteAsync(reception, $"{Patients}/{quarantined}/quarantine", new { reason = "Synthetic doubt", expectedVersion = 1 }), HttpStatusCode.NoContent);

        var reference = await BookedReferenceAsync(world, Phone(5), "Legacy Booked Synthetic", Slot(0)); // OTP proofs, grant, appointment
        var booked = await PatientOfAsync(reference);
        await ManagementTokenAsync(world, Phone(5), reference); // management proof
        AssertCode(await StatusAsync(reception, reference, "checked_in", 1), HttpStatusCode.OK);
        AssertCode(await WriteAsync(reception, $"/api/admin/appointments/{reference}/subject", new { subjectPatientId = booked, expectedSequence = 0 }),
            HttpStatusCode.NoContent);
        await ActivateSharingAsync();
        var provisional = await PatientOfAsync(await BookedReferenceAsync(world, Phone(5), "Legacy Provisional Synthetic", Slot(1)));
        AssertCode(await WriteAsync(reception, "/api/admin/appointments", new
        {
            patientName = "Legacy Exact Synthetic", phone = Phone(1), doctorId = world.Doctor, serviceId = world.Service, startAtUtc = Slot(2), patientId = exact,
        }), HttpStatusCode.Created); // staff booking with its stored receipt

        AssertCode(await DemographicsAsync(reception, exact, 1, email: "legacy.exact@example.test"), HttpStatusCode.NoContent);
        AssertCode(await WriteAsync(reception, $"{Patients}/{exact}/contacts", new { phone = Phone(6), expectedVersion = 2 }), HttpStatusCode.NoContent);
        var contact = (await RowsAsync($"SELECT id::text FROM patients.contact_points WHERE patient_id = '{exact}' AND value = '{Phone(6)}'")).Single();
        AssertCode(await WriteAsync(reception, $"{Patients}/{exact}/contacts/{contact}/end", new { reason = "Synthetic: number given up", expectedVersion = 3 }),
            HttpStatusCode.NoContent);
        AssertCode(await WriteAsync(reception, $"{Patients}/{unknownDob}/name-correction",
            new { newName = "Legacy Unknown Fixed Synthetic", reason = "Synthetic typo", expectedVersion = 1, confirmedInPerson = true }), HttpStatusCode.NoContent);
        AssertCode(await WriteAsync(doctor, $"{Patients}/{estimatedDob}/archive", new { reason = "Synthetic", expectedVersion = 1 }), HttpStatusCode.NoContent);
        AssertCode(await WriteAsync(doctor, $"{Patients}/{estimatedDob}/reactivate", new { reason = "Synthetic", expectedVersion = 2 }), HttpStatusCode.NoContent);
        var mergeSource = await RecordAsync(reception, 7, "Legacy Merge Source Synthetic", sex: null);
        var mergeTarget = await RecordAsync(reception, 8, "Legacy Merge Target Synthetic", sex: null);
        AssertCode(await WriteAsync(doctor, $"{Patients}/merges", new
        {
            sourceId = mergeSource, targetId = mergeTarget, expectedSourceVersion = 1, expectedTargetVersion = 1,
            reason = "Synthetic: same person", comparisonConfirmed = true,
        }), HttpStatusCode.Created);
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.patients WHERE sex IS NOT NULL OR identity_status = 'verified'"));
        Assert.Equal("provisional", await StatusOfAsync(provisional));

        var cs = new NpgsqlConnectionStringBuilder(Database.ConnectionString);
        var container = GetContainerName(cs);
        var populatedDump = $"/tmp/vmig01_populated_{Guid.NewGuid():N}.dump";
        var m4Dump = $"/tmp/vmig01_m4_{Guid.NewGuid():N}.dump";
        try
        {
            // ── 2. A separate database at the actual M4 boundary: restored copy, M4b rolled back (allowed: no V-1 data) ──
            DockerExec(container, $"pg_dump -U {cs.Username} -Fc -f {populatedDump} {cs.Database}");
            var m4Cs = await Database.CreateDatabaseAsync();
            DockerExec(container, $"pg_restore -U {cs.Username} -d {new NpgsqlConnectionStringBuilder(m4Cs).Database} {populatedDump}");
            await using var m4Services = PostgresDatabaseFixture.BuildServices(m4Cs);
            await using var m4Scope = m4Services.CreateAsyncScope();
            await m4Scope.ServiceProvider.GetRequiredService<PatientsDbContext>().GetService<IMigrator>().MigrateAsync(M4, cancellationToken: Ct);
            Assert.Equal([M4b], await PendingAsync(m4Scope.ServiceProvider));
            await using var m4 = new NpgsqlConnection(m4Cs);
            await m4.OpenAsync(Ct);

            // The same patients schema as a database migrated to M4 from scratch.
            var freshCs = await Database.CreateDatabaseAsync();
            await using (var freshServices = PostgresDatabaseFixture.BuildServices(freshCs))
            await using (var freshScope = freshServices.CreateAsyncScope())
            {
                await freshScope.ServiceProvider.GetRequiredService<PatientsDbContext>().GetService<IMigrator>().MigrateAsync(M4, cancellationToken: Ct);
            }

            await using (var fresh = new NpgsqlConnection(freshCs))
            {
                await fresh.OpenAsync(Ct);
                Assert.Equal(await QueryStringsAsync(fresh, PatientsSchema), await QueryStringsAsync(m4, PatientsSchema));
            }

            // Writes of an earlier build at the M4 boundary: a new record and its estimated-DOB edit.
            var oldBuild = Guid.CreateVersion7();
            await ExecuteAsync(m4, OldInsert, ("id", oldBuild), ("name", "Legacy Old Build Synthetic"), ("phone", Phone(9)),
                ("at", new DateTime(2029, 1, 1, 8, 0, 0, DateTimeKind.Utc)));
            await ExecuteAsync(m4,
                "INSERT INTO patients.patient_revisions (patient_id, version, action, snapshot, changed_by_staff_id, changed_at_utc) VALUES (@id, 2, 'demographics', '{}', gen_random_uuid(), now()); " +
                "UPDATE patients.patients SET date_of_birth = DATE '1971-01-01', dob_precision = 'estimated', version = 2 WHERE id = @id", ("id", oldBuild));

            // ── 3. Inventory of the M4 database: every table, counts and content checksums over the M4 columns ──
            var columns = await ColumnsAsync(m4);
            var inventory = await InventoryAsync(m4, columns);
            var identity = await QueryStringsAsync(m4, IdentityRows);
            Assert.Equal(["provisional", "quarantined", "unverified"], await QueryStringsAsync(m4, "SELECT DISTINCT identity_status FROM patients.patients ORDER BY 1"));
            Assert.Equal(["estimated", "exact", "unknown"], await QueryStringsAsync(m4,
                "SELECT DISTINCT coalesce(dob_precision, 'unknown') FROM patients.patients WHERE record_status = 'active' ORDER BY 1"));
            Assert.Equal(["active", "merged"], await QueryStringsAsync(m4, "SELECT DISTINCT record_status FROM patients.patients ORDER BY 1"));
            foreach (var table in new[]
                     {
                         "booking.appointments", "booking.appointment_subjects", "booking.appointment_history", "booking.idempotency_records",
                         "patients.channel_grants", "patients.contact_points", "patients.verification_proofs", "patients.management_proofs",
                         "patients.otp_challenges", "patients.patient_revisions", "patients.patient_name_revisions", "patients.review_cases",
                         "patients.patient_merges",
                     })
            {
                Assert.True(long.Parse((await QueryStringsAsync(m4, $"SELECT count(*)::text FROM {table}")).Single()) > 0, $"{table} is empty");
            }

            // ── 4. Back up the M4 database, restore it into another database and upgrade that one to M4b ──
            DockerExec(container, $"pg_dump -U {cs.Username} -Fc -f {m4Dump} {new NpgsqlConnectionStringBuilder(m4Cs).Database}");
            var upgradeCs = await Database.CreateDatabaseAsync();
            DockerExec(container, $"pg_restore -U {cs.Username} -d {new NpgsqlConnectionStringBuilder(upgradeCs).Database} {m4Dump}");
            await using var upgradeServices = PostgresDatabaseFixture.BuildServices(upgradeCs);
            await using var upgradeScope = upgradeServices.CreateAsyncScope();
            var patients = upgradeScope.ServiceProvider.GetRequiredService<PatientsDbContext>();
            await using var upgrade = new NpgsqlConnection(upgradeCs);
            await upgrade.OpenAsync(Ct);
            Assert.Equal([M4b], await PendingAsync(upgradeScope.ServiceProvider));
            Assert.Equal(inventory, await InventoryAsync(upgrade, columns)); // the restore itself is faithful

            await patients.Database.MigrateAsync(Ct);

            Assert.Empty(await PendingAsync(upgradeScope.ServiceProvider));
            Assert.Equal(inventory, await InventoryAsync(upgrade, columns)); // ids, record numbers, versions, statuses, history
            Assert.Equal(identity, await QueryStringsAsync(upgrade, IdentityRows));
            Assert.Equal(["0"], await QueryStringsAsync(upgrade,
                "SELECT count(*)::text FROM patients.patients WHERE sex IS NOT NULL OR current_verification_id IS NOT NULL OR identity_status = 'verified'"));
            Assert.Equal(["0"], await QueryStringsAsync(upgrade, "SELECT count(*)::text FROM patients.patient_identity_verifications"));

            // The gate stays off: no marker, no evidence, no verified status.
            Assert.Equal(["0"], await QueryStringsAsync(upgrade,
                "SELECT count(*)::text FROM patients.identity_markers WHERE marker IN ('patient_confirmation_enabled', 'first_formal_verification')"));
            var version = int.Parse((await QueryStringsAsync(upgrade, $"SELECT version::text FROM patients.patients WHERE id = '{exact}'")).Single());
            var gate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(upgrade,
                "INSERT INTO patients.patient_identity_verifications (id, patient_id, patient_version, action, method, in_person_confirmed, full_name, date_of_birth, dob_precision, sex, actor_staff_id, created_at_utc) " +
                $"VALUES (gen_random_uuid(), '{exact}', {version + 1}, 'verified', 'in_person_patient_confirmation', true, 'Legacy Exact Synthetic', '{Dob}', 'exact', 'female', gen_random_uuid(), now())"));
            Assert.Equal("ck_patient_confirmation_enabled", gate.ConstraintName);
            await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(upgrade, $"UPDATE patients.patients SET identity_status = 'verified' WHERE id = '{exact}'"));

            // ── 5. Guarded rollback: allowed while untouched (and reapplied), refused once a sex is recorded ──
            var migrator = patients.GetService<IMigrator>();
            await migrator.MigrateAsync(M4, cancellationToken: Ct);
            Assert.Equal(inventory, await InventoryAsync(upgrade, columns));
            await patients.Database.MigrateAsync(Ct);
            await ExecuteAsync(upgrade,
                "INSERT INTO patients.patient_revisions (patient_id, version, action, snapshot, changed_by_staff_id, changed_at_utc) " +
                $"VALUES ('{exact}', {version + 1}, 'demographics', '{{}}', gen_random_uuid(), now()); " +
                $"UPDATE patients.patients SET sex = 'female', version = {version + 1} WHERE id = '{exact}'");
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => migrator.MigrateAsync(M4, cancellationToken: Ct));
            Assert.Contains("Cannot roll back PatientIdentityVerification", FindPostgresException(refused)?.MessageText, StringComparison.Ordinal);
            Assert.Empty(await PendingAsync(upgradeScope.ServiceProvider));
            Assert.Equal(["female"], await QueryStringsAsync(upgrade, $"SELECT sex FROM patients.patients WHERE id = '{exact}'"));
        }
        finally
        {
            DockerExec(container, $"rm -f {populatedDump} {m4Dump}");
        }
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    /// <summary>Pending migrations of every module, in module order.</summary>
    private static async Task<List<string>> PendingAsync(IServiceProvider services)
    {
        var pending = new List<string>();
        foreach (var context in new DbContext[]
                 {
                     services.GetRequiredService<ClinicDbContext>(), services.GetRequiredService<BookingDbContext>(),
                     services.GetRequiredService<PatientsDbContext>(), services.GetRequiredService<IdentityAccessDbContext>(),
                 })
        {
            pending.AddRange(await context.Database.GetPendingMigrationsAsync(Ct));
        }

        return pending;
    }

    /// <summary>Every application table with its columns as the M4 database has them.</summary>
    private static async Task<Dictionary<string, string>> ColumnsAsync(NpgsqlConnection connection) =>
        (await QueryStringsAsync(connection,
            "SELECT c.table_schema || '.' || c.table_name || '=' || string_agg(quote_ident(c.column_name), ', ' ORDER BY c.ordinal_position) " +
            "FROM information_schema.columns c JOIN information_schema.tables t ON t.table_schema = c.table_schema AND t.table_name = c.table_name " +
            "WHERE t.table_type = 'BASE TABLE' AND c.table_schema NOT IN ('pg_catalog', 'information_schema') AND c.table_name <> '__ef_migrations_history' " +
            "GROUP BY c.table_schema, c.table_name"))
        .Select(line => line.Split('=', 2)).ToDictionary(parts => parts[0], parts => parts[1], StringComparer.Ordinal);

    /// <summary>Per table: row count and an order-independent checksum of the given columns.</summary>
    private static async Task<List<string>> InventoryAsync(NpgsqlConnection connection, Dictionary<string, string> columns)
    {
        var lines = new List<string>();
        foreach (var (table, list) in columns.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            lines.AddRange(await QueryStringsAsync(connection,
                $"SELECT '{table}:' || count(*) || ':' || coalesce(md5(string_agg(r, E'\\n' ORDER BY r)), '-') FROM (SELECT ROW({list})::text AS r FROM {table}) x"));
        }

        return lines;
    }

    private static string GetContainerName(NpgsqlConnectionStringBuilder cs) => cs.Port switch
    {
        5544 => "orch-pg",
        _ => "pr46-pg", // 127.0.0.1:5545
    };

    private static void SkipIfDockerUnavailable()
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("docker", "info")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            });
            process?.WaitForExit(10000);
            Assert.SkipUnless(process?.ExitCode == 0, "docker is not available: pg_dump and pg_restore run inside the PostgreSQL container.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Skip("docker is not installed: pg_dump and pg_restore run inside the PostgreSQL container.");
        }
    }

    private static void DockerExec(string container, string cmd)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("docker", $"exec {container} sh -c \"{cmd}\"")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        using var proc = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("docker exec failed to start");
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(60000);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"docker exec '{cmd}' exited {proc.ExitCode}: {stderr}");
        }
    }
}
