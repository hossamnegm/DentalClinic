using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Patients.Persistence;
using Npgsql;
using System.Net;

namespace DentalClinic.Api.Tests.Identity;

/// <summary>
/// AC-VMIG-01 (Issue #49): backup/restore rehearsal on populated synthetic confirmation data.
/// Seeds a source DB via the API, pg_dump (via docker exec) → restore → verify no pending migrations,
/// then compares row counts and content checksums. Verifies confirmation data survives the cycle intact.
/// </summary>
public sealed class IdentityBackupRestoreTests(PostgresDatabaseFixture database) : ConfirmationTestBase(database)
{
    [Fact]
    public async Task AC_VMIG_01_backup_restore_and_verify_preserves_all_confirmation_data()
    {
        Database.SkipIfUnavailable();
        SkipIfDockerUnavailable();

        // ── 1. Seed source DB via the API ──────────────────────────────────────
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);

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
            "coalesce(sex,''), coalesce(reason_code,''), actor_staff_id::text)) " +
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
                "coalesce(sex,''), coalesce(reason_code,''), actor_staff_id::text)) " +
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

    // ── helpers ───────────────────────────────────────────────────────────────

    private static string GetContainerName(NpgsqlConnectionStringBuilder cs)
    {
        // The container serving port 5545 is pr46-pg; 5544 is orch-pg. Fall back to guessing by port.
        return cs.Port switch
        {
            5545 => "pr46-pg",
            5544 => "orch-pg",
            _ => "pr46-pg",
        };
    }

    private static void SkipIfDockerUnavailable()
    {
        try
        {
            var r = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("docker", "info")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            });
            r?.WaitForExit(10000);
            if (r?.ExitCode != 0)
            {
                throw new SkipTestException("docker not available");
            }
        }
        catch (Exception ex) when (ex is not SkipTestException)
        {
            throw new SkipTestException($"docker not available: {ex.Message}");
        }
    }

    private static void DockerExec(string container, string cmd)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("docker", $"exec {container} sh -c \"{cmd}\"")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        var proc = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("docker exec failed to start");
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(60000);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"docker exec '{cmd}' exited {proc.ExitCode}: {stderr}");
        }
    }

    private sealed class SkipTestException(string message) : Exception(message) { }
}
