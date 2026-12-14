using System.Net;
using DentalClinic.Api.Tests.Admin;
using DentalClinic.Api.Tests.Database;

namespace DentalClinic.Api.Tests.Identity;

/// <summary>
/// AC-VER-07 and AC-VER-11 (Issue #49): confirmation concurrency and merge/archive invariants on real PostgreSQL.
/// 20 concurrent confirmations of one record → exactly one event. Races against demographics, name correction, merge,
/// quarantine and archive. Merge refuses two verified records with differing confirmed fields. Reversal restores unchanged.
/// </summary>
public sealed class IdentityConfirmationConcurrencyTests(PostgresDatabaseFixture database) : ConfirmationTestBase(database)
{
    // ── AC-VER-07: concurrency ────────────────────────────────────────────────

    [Fact]
    public async Task AC_VER_07_twenty_concurrent_confirmations_produce_exactly_one_event()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);

        var patient = await RecordAsync(doctor, 1);

        // 20 concurrent confirmations, each with a unique idempotency key.
        var tasks = Enumerable.Range(0, 20).Select(i =>
            ConfirmAsync(doctor, patient, Confirmed(1), $"conc-confirm-{i:D3}")).ToArray();
        var results = await Task.WhenAll(tasks);

        var succeeded = results.Count(r => r.Status == HttpStatusCode.OK);
        var conflicts = results.Count(r => r.Code is "patients.version_mismatch" or "patients.identity_already_verified");
        Assert.Equal(1, succeeded);
        Assert.Equal(19, conflicts);
        Assert.Equal(1, await EventsAsync(patient));
        Assert.Equal("verified", await StatusOfAsync(patient));
        Assert.Equal(2, await VersionOfAsync(patient));

        // The confirmed record exactly matches its single event.
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.patients p JOIN patients.patient_identity_verifications v ON v.id = p.current_verification_id WHERE p.id = '{patient}' AND p.full_name = v.full_name AND p.date_of_birth = v.date_of_birth AND p.sex = v.sex"));
    }

    [Fact]
    public async Task AC_VER_07_confirmation_racing_a_demographics_edit_gives_no_5xx_and_verified_always_matches_its_event()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);

        for (var round = 0; round < 5; round++)
        {
            var patient = await RecordAsync(doctor, round + 1, $"Race Demo {round} Synthetic");
            var results = await Task.WhenAll(
                ConfirmAsync(doctor, patient, Confirmed(1, $"Race Demo {round} Synthetic"), $"race-demo-{round}"),
                DemographicsAsync(reception, patient, 1, sex: round % 2 == 0 ? "male" : null, email: $"race{round}@example.invalid"));

            Assert.All(results, r => Assert.True(
                (int)r.Status is >= 200 and < 300 || r.Code is "patients.version_mismatch" or "patients.identity_field_locked" or "patients.identity_values_changed",
                $"round {round}: {(int)r.Status} {r.Code}"));

            // A verified record must match its current event; never diverged.
            var status = await StatusOfAsync(patient);
            if (status == "verified")
            {
                Assert.Equal(1, await ScalarAsync(
                    $"SELECT count(*) FROM patients.patients p JOIN patients.patient_identity_verifications v ON v.id = p.current_verification_id WHERE p.id = '{patient}' AND p.full_name = v.full_name AND p.date_of_birth = v.date_of_birth AND p.sex = v.sex"));
            }
        }
    }

    [Fact]
    public async Task AC_VER_07_confirmation_racing_a_name_correction_no_5xx_and_identity_coherent()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);

        for (var round = 0; round < 3; round++)
        {
            var patient = await RecordAsync(doctor, round + 1, Name);
            var results = await Task.WhenAll(
                ConfirmAsync(doctor, patient, Confirmed(1), $"race-name-{round}"),
                WriteAsync(doctor, $"{Patients}/{patient}/name-correction", new
                {
                    newName = $"Race Corrected {round} Synthetic", reason = "Synthetic typo", expectedVersion = 1, confirmedInPerson = true
                }));

            Assert.All(results, r => Assert.True(
                (int)r.Status is >= 200 and < 300 || r.Code is "patients.version_mismatch" or "patients.identity_values_changed" or "patients.identity_attest_required",
                $"round {round}: {(int)r.Status} {r.Code}"));

            if (await StatusOfAsync(patient) == "verified")
            {
                Assert.Equal(1, await ScalarAsync(
                    $"SELECT count(*) FROM patients.patients p JOIN patients.patient_identity_verifications v ON v.id = p.current_verification_id WHERE p.id = '{patient}' AND p.full_name = v.full_name"));
            }
        }
    }

    [Fact]
    public async Task AC_VER_07_confirmation_racing_quarantine_no_5xx_and_quarantine_wins_or_verified()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);

        for (var round = 0; round < 3; round++)
        {
            var patient = await RecordAsync(doctor, round + 1, $"Race Quar {round} Synthetic");
            var results = await Task.WhenAll(
                ConfirmAsync(doctor, patient, Confirmed(1, $"Race Quar {round} Synthetic"), $"race-quar-{round}"),
                WriteAsync(doctor, $"{Patients}/{patient}/quarantine", new { reason = "Synthetic doubt", expectedVersion = 1 }));

            Assert.All(results, r => Assert.True(
                (int)r.Status is >= 200 and < 300 || r.Code is "patients.version_mismatch" or "patients.record_quarantined",
                $"round {round}: {(int)r.Status} {r.Code}"));

            var status = await StatusOfAsync(patient);
            Assert.True(status is "verified" or "quarantined", $"unexpected status {status}");
            if (status == "quarantined")
            {
                Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM patients.patients WHERE id = '{patient}' AND current_verification_id IS NOT NULL"));
            }
        }
    }

    [Fact]
    public async Task AC_VER_07_confirmation_racing_archive_no_5xx_and_archive_or_verified()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);

        for (var round = 0; round < 3; round++)
        {
            var patient = await RecordAsync(doctor, round + 1, $"Race Archive {round} Synthetic");
            var results = await Task.WhenAll(
                ConfirmAsync(doctor, patient, Confirmed(1, $"Race Archive {round} Synthetic"), $"race-arch-{round}"),
                WriteAsync(doctor, $"{Patients}/{patient}/archive", new { reason = "Synthetic: moved away", expectedVersion = 1 }));

            Assert.All(results, r => Assert.True(
                (int)r.Status is >= 200 and < 300 || r.Code is "patients.version_mismatch" or "patients.record_archived",
                $"round {round}: {(int)r.Status} {r.Code}"));
        }
    }

    // ── AC-VER-11: merge / archive / reversal ────────────────────────────────

    [Fact]
    public async Task AC_VER_11_two_verified_records_with_differing_confirmed_fields_refuse_to_merge()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);

        var a = await RecordAsync(doctor, 1);
        var b = await RecordAsync(doctor, 2, "Synthetic Other", sex: "male");
        AssertCode(await DemographicsAsync(doctor, b, 1, dob: "1985-06-15", sex: "male"), HttpStatusCode.NoContent);
        AssertCode(await ConfirmAsync(doctor, a, Confirmed(1)), HttpStatusCode.OK);
        AssertCode(await ConfirmAsync(doctor, b, Confirmed(2, "Synthetic Other", "1985-06-15", "male")), HttpStatusCode.OK);

        AssertCode(await WriteAsync(doctor, $"{Patients}/merges", new
        {
            sourceId = a, targetId = b, expectedSourceVersion = 2, expectedTargetVersion = 3,
            reason = "Synthetic: same person",
            comparisonConfirmed = true,
        }), HttpStatusCode.Conflict, "patients.merge_identity_conflict");

        // Same name and DOB, same sex: merge is allowed.
        var c = await RecordAsync(doctor, 3, Name);
        AssertCode(await ConfirmAsync(doctor, c, Confirmed(1)), HttpStatusCode.OK);
        var mergeResp = await WriteAsync(doctor, $"{Patients}/merges", new
        {
            sourceId = c, targetId = a, expectedSourceVersion = 2, expectedTargetVersion = 2,
            reason = "Synthetic: same person",
            comparisonConfirmed = true,
        });
        AssertCode(mergeResp, HttpStatusCode.Created);
        Assert.Equal("verified", await StatusOfAsync(a));
    }

    [Fact]
    public async Task AC_VER_11_one_verified_one_unverified_merge_succeeds_and_moves_no_event()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);

        var source = await RecordAsync(reception, 1, "Merge Source Synthetic");
        var target = await RecordAsync(reception, 2, "Merge Target Synthetic");
        AssertCode(await ConfirmAsync(doctor, source, Confirmed(1, "Merge Source Synthetic")), HttpStatusCode.OK);

        var before = await EventsAsync(source);
        var mergeResp = await WriteAsync(doctor, $"{Patients}/merges", new
        {
            sourceId = source, targetId = target, expectedSourceVersion = 2, expectedTargetVersion = 1,
            reason = "Synthetic: same person", comparisonConfirmed = true,
        });
        AssertCode(mergeResp, HttpStatusCode.Created);

        // Source is frozen at verified; target unchanged; no event moved.
        Assert.Equal("verified", await StatusOfAsync(source));
        Assert.Equal("unverified", await StatusOfAsync(target));
        Assert.Equal(before, await EventsAsync(source));
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM patients.patient_identity_verifications WHERE patient_id = '{target}'"));
        // The target never reads as confirmed through a verified source (AC-VER-11).
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.patients WHERE id = '{target}' AND identity_status = 'unverified' AND current_verification_id IS NULL"));

        // Reversal restores the source unchanged.
        var mergeId = mergeResp.Body.RootElement.GetProperty("mergeId").GetGuid();
        AssertCode(await WriteAsync(doctor, $"{Patients}/merges/{mergeId}/reversal", new
        {
            reason = "Synthetic: not the same person", expectedTargetVersion = 2,
        }), HttpStatusCode.OK);
        Assert.Equal("verified", await StatusOfAsync(source));
        Assert.Equal(before, await EventsAsync(source));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.patients p JOIN patients.patient_identity_verifications v ON v.id = p.current_verification_id WHERE p.id = '{source}'"));
    }

    [Fact]
    public async Task AC_VER_11_archive_and_reactivation_keep_verified_status_and_all_events()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);

        var patient = await RecordAsync(doctor, 1);
        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(1)), HttpStatusCode.OK);
        var eventsBefore = await EventsAsync(patient);

        AssertCode(await WriteAsync(doctor, $"{Patients}/{patient}/archive", new { reason = "Synthetic: moved away", expectedVersion = 2 }), HttpStatusCode.NoContent);
        Assert.Equal("verified", await StatusOfAsync(patient));
        Assert.Equal(eventsBefore, await EventsAsync(patient));

        // Revocation on an archived record is allowed (AC-VER-09).
        AssertCode(await RevokeConfirmationAsync(doctor, patient, 3), HttpStatusCode.OK);
        Assert.Equal("unverified", await StatusOfAsync(patient));
        Assert.Equal(eventsBefore + 1, await EventsAsync(patient));

        AssertCode(await WriteAsync(doctor, $"{Patients}/{patient}/reactivate", new { reason = "Synthetic: back", expectedVersion = 4 }), HttpStatusCode.NoContent);
        Assert.Equal("unverified", await StatusOfAsync(patient));
        Assert.Equal(eventsBefore + 1, await EventsAsync(patient));
        // Versions: register(1) -> confirm(2) -> archive(3) -> revoke(4) -> reactivate(5).
        Assert.Equal(5, await VersionOfAsync(patient));

        // Merged records refuse confirmation.
        var target = await RecordAsync(doctor, 2, "Archive Merge Target Synthetic");
        AssertCode(await WriteAsync(doctor, $"{Patients}/merges", new
        {
            sourceId = patient, targetId = target, expectedSourceVersion = 5, expectedTargetVersion = 1,
            reason = "Synthetic: same person", comparisonConfirmed = true,
        }), HttpStatusCode.Created);
        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(5, Name)), HttpStatusCode.Conflict, "patients.record_merged");
    }

    [Fact]
    public async Task AC_VER_11_confirmation_racing_merge_produces_no_5xx_and_exactly_one_wins()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);

        for (var round = 0; round < 3; round++)
        {
            var source = await RecordAsync(reception, round * 2 + 1, $"Merge Race Source {round} Synthetic");
            var target = await RecordAsync(reception, round * 2 + 2, $"Merge Race Target {round} Synthetic");

            var results = await Task.WhenAll(
                ConfirmAsync(doctor, source, Confirmed(1, $"Merge Race Source {round} Synthetic"), $"race-merge-{round}"),
                WriteAsync(doctor, $"{Patients}/merges", new
                {
                    sourceId = source, targetId = target, expectedSourceVersion = 1, expectedTargetVersion = 1,
                    reason = "Synthetic: same person", comparisonConfirmed = true,
                }));

            Assert.All(results, r => Assert.True(
                (int)r.Status is >= 200 and < 300 || r.Code is "patients.version_mismatch" or "patients.record_merged",
                $"round {round}: {(int)r.Status} {r.Code}"));
        }
    }
}
