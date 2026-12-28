using System.Net;
using DentalClinic.Api.Tests.Admin;
using DentalClinic.Api.Tests.Database;

namespace DentalClinic.Api.Tests.Identity;

/// <summary>
/// PR #53 review, findings 4 and 5: reception and a mismatch on a confirmed record, correction racing revocation,
/// rollback on audit or review-case failure, replays after later changes, contact edits and merge/reversal on real
/// PostgreSQL.
/// </summary>
public sealed class ConfirmationReviewRegressionTests(PostgresDatabaseFixture database) : ConfirmationTestBase(database)
{
    /// <summary>Everything a confirmation command may write, per table, in a stable order.</summary>
    private const string State =
        "SELECT concat_ws(' # ', " +
        "(SELECT string_agg(id || ':' || version || ':' || identity_status || ':' || coalesce(current_verification_id::text, '-') || ':' || full_name || ':' || coalesce(date_of_birth::text, '-'), ',' ORDER BY id) FROM patients.patients), " +
        "(SELECT string_agg(id::text, ',' ORDER BY id) FROM patients.patient_identity_verifications), " +
        "(SELECT string_agg(patient_id || ':' || version || ':' || action, ',' ORDER BY patient_id, version) FROM patients.patient_revisions), " +
        "(SELECT string_agg(id || ':' || kind || ':' || status || ':' || occurrences, ',' ORDER BY id) FROM patients.review_cases), " +
        "(SELECT string_agg(patient_id || ':' || version, ',' ORDER BY patient_id, version) FROM patients.patient_name_revisions), " +
        "(SELECT string_agg(marker, ',' ORDER BY marker) FROM patients.identity_markers))";

    private static Guid Id(AdminResponse response, string property) => response.Body.RootElement.GetProperty(property).GetGuid();

    // ---------------- Finding 4: reception and a mismatch on a confirmed record ----------------

    [Fact]
    public async Task Reception_cannot_change_or_remove_a_confirmation_and_authorized_staff_record_the_mismatch()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var patient = await RecordAsync(reception, 1);
        var other = await RecordAsync(reception, 2, "Synthetic Second");
        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(1)), HttpStatusCode.OK);
        AssertCode(await ConfirmAsync(doctor, other, Confirmed(1, "Synthetic Second")), HttpStatusCode.OK);
        var before = await RowsAsync(State);

        // Reception: no confirmed field, no removal of trust, no way round the quarantine permission.
        AssertCode(await DemographicsAsync(reception, patient, 2, dob: "1990-04-03"), HttpStatusCode.Conflict, "patients.identity_field_locked");
        AssertCode(await DemographicsAsync(reception, patient, 2, sex: "male"), HttpStatusCode.Conflict, "patients.identity_field_locked");
        AssertCode(await DemographicsAsync(reception, patient, 2, precision: "estimated"), HttpStatusCode.Conflict, "patients.identity_field_locked");
        AssertCode(await WriteAsync(reception, $"{Patients}/{patient}/name-correction",
            new { newName = "Synthetic Renamed", reason = "Synthetic doubt", expectedVersion = 2, confirmedInPerson = true }),
            HttpStatusCode.Forbidden, "patients.identity_attest_required");
        AssertCode(await WriteAsync(reception, $"{Patients}/{patient}/quarantine", new { reason = "Synthetic doubt", expectedVersion = 2 }),
            HttpStatusCode.Forbidden, "patients.identity_attest_required");
        AssertCode(await RevokeConfirmationAsync(reception, patient, 2), HttpStatusCode.Forbidden);
        AssertCode(await RejectAsync(reception, patient, 2), HttpStatusCode.Forbidden);
        AssertCode(await CorrectAsync(reception, patient, 2, "1990-04-03"), HttpStatusCode.Forbidden);
        AssertCode(await WriteAsync(reception, $"{Patients}/{patient}/archive", new { reason = "Synthetic", expectedVersion = 2 }), HttpStatusCode.Forbidden);
        Assert.Equal(before, await RowsAsync(State));

        // A doctor or clinic_admin cannot record a mismatch on a confirmed record without first removing trust ...
        AssertCode(await RejectAsync(doctor, patient, 2), HttpStatusCode.Conflict, "patients.identity_already_verified");
        // ... then: revoke (reason) and reject, which opens a mismatch case and blocks a fresh confirmation.
        AssertCode(await RevokeConfirmationAsync(doctor, patient, 2), HttpStatusCode.OK);
        var rejected = await RejectAsync(doctor, patient, 3, "different_person");
        AssertCode(rejected, HttpStatusCode.OK);
        var mismatch = Id(rejected, "reviewCaseId");
        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(4)), HttpStatusCode.Conflict, "patients.identity_mismatch_open");
        // The other path, in one step: quarantine of the confirmed record (revocation + quarantine + quarantine case).
        AssertCode(await WriteAsync(doctor, $"{Patients}/{other}/quarantine", new { reason = "Synthetic doubt", expectedVersion = 2 }), HttpStatusCode.NoContent);
        Assert.Equal("quarantined", await StatusOfAsync(other));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.patient_identity_verifications WHERE patient_id = '{other}' AND action = 'revoked' AND reason_code = 'quarantined'"));

        // Both cases are in the review queue that reception reads.
        var queue = await reception.SendAsync(HttpMethod.Get, $"{Patients}/review-cases");
        AssertCode(queue, HttpStatusCode.OK);
        var open = queue.Body.RootElement.GetProperty("items").EnumerateArray()
            .Select(c => (Id: c.GetProperty("id").GetGuid(), Kind: c.GetProperty("kind").GetString())).ToList();
        Assert.Contains((mismatch, "verification_mismatch"), open);
        Assert.Contains(open, c => c.Kind == "quarantine");

        // Existing 002B review-queue rule (design §4.2): reception may close the mismatch case with a reason. That never
        // confirms anyone, and reception still cannot confirm (owner decision listed in the PR).
        AssertCode(await ResolveCaseAsync(reception, mismatch, 1), HttpStatusCode.NoContent);
        Assert.Equal("unverified", await StatusOfAsync(patient));
        AssertCode(await ConfirmAsync(reception, patient, Confirmed(4)), HttpStatusCode.Forbidden);
    }

    // ---------------- Finding 5: regression evidence ----------------

    [Fact]
    public async Task Correction_racing_revocation_lets_exactly_one_win_and_the_record_matches_its_events()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        using var admin = await StaffAsync(world.Factory, "admin.one", ["clinic_admin"]);

        for (var round = 0; round < 6; round++)
        {
            var name = $"Race Revoke {round} Synthetic";
            var patient = await RecordAsync(doctor, round + 1, name);
            AssertCode(await ConfirmAsync(doctor, patient, Confirmed(1, name)), HttpStatusCode.OK);

            var results = await Task.WhenAll(
                CorrectAsync(doctor, patient, 2, "1990-04-03", name),
                RevokeConfirmationAsync(admin, patient, 2));

            Assert.Equal(1, results.Count(r => r.Status == HttpStatusCode.OK));
            Assert.Equal(1, results.Count(r => r.Code == "patients.version_mismatch"));
            Assert.Equal(3, await VersionOfAsync(patient));
            Assert.Equal(2, await EventsAsync(patient));
            var last = (await RowsAsync($"SELECT action FROM patients.patient_identity_verifications WHERE patient_id = '{patient}' AND patient_version = 3")).Single();
            if (last == "corrected")
            {
                Assert.Equal(1, await ScalarAsync(
                    $"SELECT count(*) FROM patients.patients p JOIN patients.patient_identity_verifications v ON v.id = p.current_verification_id " +
                    $"WHERE p.id = '{patient}' AND p.identity_status = 'verified' AND v.patient_version = 3 AND p.date_of_birth = v.date_of_birth AND p.date_of_birth = '1990-04-03'"));
            }
            else
            {
                Assert.Equal("revoked", last);
                Assert.Equal(1, await ScalarAsync(
                    $"SELECT count(*) FROM patients.patients WHERE id = '{patient}' AND identity_status = 'unverified' AND current_verification_id IS NULL AND date_of_birth = '{Dob}'"));
            }

            Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.patient_revisions WHERE patient_id = '{patient}' AND version = 3 AND action = 'identity_{last}'"));
        }
    }

    [Fact]
    public async Task An_access_audit_failure_rolls_back_every_confirmation_command()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        var unconfirmed = await RecordAsync(doctor, 1);
        var confirmed = await RecordAsync(doctor, 2, "Synthetic Second");
        AssertCode(await ConfirmAsync(doctor, confirmed, Confirmed(1, "Synthetic Second")), HttpStatusCode.OK);
        var before = await RowsAsync(State);

        await ExecuteAsync("ALTER TABLE identity_access.access_audit ADD CONSTRAINT ck_test_refuse CHECK (false) NOT VALID");
        try
        {
            AssertCode(await ConfirmAsync(doctor, unconfirmed, Confirmed(1)), HttpStatusCode.ServiceUnavailable, "audit.unavailable");
            AssertCode(await RejectAsync(doctor, unconfirmed, 1), HttpStatusCode.ServiceUnavailable, "audit.unavailable");
            AssertCode(await CorrectAsync(doctor, confirmed, 2, "1990-04-03", "Synthetic Second"), HttpStatusCode.ServiceUnavailable, "audit.unavailable");
            AssertCode(await RevokeConfirmationAsync(doctor, confirmed, 2), HttpStatusCode.ServiceUnavailable, "audit.unavailable");
            AssertCode(await WriteAsync(doctor, $"{Patients}/{confirmed}/name-correction",
                new { newName = "Synthetic Renamed", reason = "Synthetic typo", expectedVersion = 2, confirmedInPerson = true }),
                HttpStatusCode.ServiceUnavailable, "audit.unavailable");
            AssertCode(await WriteAsync(doctor, $"{Patients}/{confirmed}/quarantine", new { reason = "Synthetic doubt", expectedVersion = 2 }),
                HttpStatusCode.ServiceUnavailable, "audit.unavailable");
        }
        finally
        {
            await ExecuteAsync("ALTER TABLE identity_access.access_audit DROP CONSTRAINT ck_test_refuse");
        }

        Assert.Equal(before, await RowsAsync(State));
    }

    [Fact]
    public async Task A_review_case_failure_rolls_back_the_rejection_and_the_quarantine_of_a_confirmed_record()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        var fresh = await RecordAsync(doctor, 1);
        var repeated = await RecordAsync(doctor, 2, "Synthetic Repeated");
        var confirmed = await RecordAsync(doctor, 3, "Synthetic Confirmed Third");
        AssertCode(await RejectAsync(doctor, repeated, 1), HttpStatusCode.OK); // an open case: the next rejection only re-occurs
        AssertCode(await ConfirmAsync(doctor, confirmed, Confirmed(1, "Synthetic Confirmed Third")), HttpStatusCode.OK);
        var before = await RowsAsync(State);

        await ExecuteAsync("ALTER TABLE patients.review_cases ADD CONSTRAINT ck_test_refuse CHECK (false) NOT VALID");
        try
        {
            AssertCode(await RejectAsync(doctor, fresh, 1), HttpStatusCode.InternalServerError); // new case refused
            AssertCode(await RejectAsync(doctor, repeated, 2), HttpStatusCode.InternalServerError); // occurrence refused
            AssertCode(await WriteAsync(doctor, $"{Patients}/{confirmed}/quarantine", new { reason = "Synthetic doubt", expectedVersion = 2 }),
                HttpStatusCode.InternalServerError);
        }
        finally
        {
            await ExecuteAsync("ALTER TABLE patients.review_cases DROP CONSTRAINT ck_test_refuse");
        }

        Assert.Equal(before, await RowsAsync(State));
        Assert.Equal("verified", await StatusOfAsync(confirmed));
    }

    [Fact]
    public async Task Replays_of_a_correction_and_a_revocation_return_their_original_results_after_later_changes()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        var patient = await RecordAsync(doctor, 1);
        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(1)), HttpStatusCode.OK);
        var correction = new
        {
            expectedVersion = 2, method = "in_person_patient_confirmation", inPersonConfirmed = true, fullName = Name,
            dateOfBirth = "1990-04-03", dobPrecision = "exact", sex = "female", reason = "Synthetic: patient restated the date",
        };
        var revocation = new { expectedVersion = 3, reason = "Synthetic: entered on the wrong record" };
        var corrected = await WriteAsync(doctor, $"{Patients}/{patient}/identity-verification/correction", correction, "correct-synthetic-0001");
        AssertCode(corrected, HttpStatusCode.OK);
        var revoked = await WriteAsync(doctor, $"{Patients}/{patient}/identity-verification/revocation", revocation, "revoke-synthetic-0001");
        AssertCode(revoked, HttpStatusCode.OK);
        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(4, dob: "1990-04-03")), HttpStatusCode.OK);
        AssertCode(await DemographicsAsync(doctor, patient, 5, dob: "1990-04-03", email: "synthetic.replay@example.test"), HttpStatusCode.NoContent);

        foreach (var (original, path, body, key, version, status) in new (AdminResponse, string, object, string, int, string)[]
                 {
                     (corrected, "correction", correction, "correct-synthetic-0001", 3, "verified"),
                     (revoked, "revocation", revocation, "revoke-synthetic-0001", 4, "unverified"),
                 })
        {
            var replay = await WriteAsync(doctor, $"{Patients}/{patient}/identity-verification/{path}", body, key);
            AssertCode(replay, HttpStatusCode.OK);
            Assert.True(replay.Body.RootElement.GetProperty("replayed").GetBoolean());
            Assert.Equal(Id(original, "eventId"), Id(replay, "eventId"));
            Assert.Equal(version, replay.Body.RootElement.GetProperty("version").GetInt32());
            Assert.Equal(status, replay.Body.RootElement.GetProperty("identityStatus").GetString());
        }

        Assert.Equal(6, await VersionOfAsync(patient));
        Assert.Equal(4, await EventsAsync(patient));
    }

    [Fact]
    public async Task Address_email_and_contact_changes_keep_a_confirmed_record_confirmed()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var patient = await RecordAsync(reception, 1);
        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(1)), HttpStatusCode.OK);
        var evidence = (await RowsAsync($"SELECT current_verification_id::text FROM patients.patients WHERE id = '{patient}'")).Single();

        AssertCode(await reception.SendAsync(HttpMethod.Put, $"{Patients}/{patient}/demographics", new
        {
            dateOfBirth = Dob, dobPrecision = "exact", email = "synthetic.confirmed@example.test", address = "1 Synthetic Street",
            reason = "Synthetic: patient moved", expectedVersion = 2,
        }), HttpStatusCode.NoContent);
        AssertCode(await WriteAsync(reception, $"{Patients}/{patient}/contacts", new { phone = Phone(7), expectedVersion = 3 }), HttpStatusCode.NoContent);
        var contact = (await RowsAsync($"SELECT id::text FROM patients.contact_points WHERE patient_id = '{patient}' AND value = '{Phone(7)}'")).Single();
        AssertCode(await WriteAsync(reception, $"{Patients}/{patient}/contacts/{contact}/end",
            new { reason = "Synthetic: number given up", expectedVersion = 4 }), HttpStatusCode.NoContent);

        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.patients WHERE id = '{patient}' AND identity_status = 'verified' AND current_verification_id = '{evidence}' " +
            $"AND version = 5 AND full_name = '{Name}' AND date_of_birth = '{Dob}' AND dob_precision = 'exact' AND sex = 'female' " +
            "AND email = 'synthetic.confirmed@example.test' AND address = '1 Synthetic Street'"));
        Assert.Equal(1, await EventsAsync(patient));
        Assert.Equal(["identity_verified", "demographics", "contact_added", "contact_ended"],
            await RowsAsync($"SELECT action FROM patients.patient_revisions WHERE patient_id = '{patient}' AND version >= 2 ORDER BY version"));
    }

    [Fact]
    public async Task Merge_and_reversal_never_move_or_grant_confirmation_and_a_merged_record_refuses_every_confirmation_command()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        var target = await RecordAsync(doctor, 1, "Merge Target Synthetic");
        var source = await RecordAsync(doctor, 2, "Merge Source Synthetic");
        AssertCode(await ConfirmAsync(doctor, target, Confirmed(1, "Merge Target Synthetic")), HttpStatusCode.OK);
        var targetEvidence = (await RowsAsync($"SELECT current_verification_id::text FROM patients.patients WHERE id = '{target}'")).Single();
        var events = await RowsAsync("SELECT v::text FROM patients.patient_identity_verifications v ORDER BY id");

        var merged = await WriteAsync(doctor, $"{Patients}/merges", new
        {
            sourceId = source, targetId = target, expectedSourceVersion = 1, expectedTargetVersion = 2,
            reason = "Synthetic: same person", comparisonConfirmed = true,
        });
        AssertCode(merged, HttpStatusCode.Created);
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.patients WHERE id = '{target}' AND identity_status = 'verified' AND current_verification_id = '{targetEvidence}' AND version = 3"));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.patients WHERE id = '{source}' AND record_status = 'merged' AND identity_status = 'unverified' AND current_verification_id IS NULL"));

        var sourceVersion = await VersionOfAsync(source);
        foreach (var refused in new[]
                 {
                     await ConfirmAsync(doctor, source, Confirmed(sourceVersion, "Merge Source Synthetic")),
                     await RejectAsync(doctor, source, sourceVersion),
                     await RevokeConfirmationAsync(doctor, source, sourceVersion),
                     await CorrectAsync(doctor, source, sourceVersion, "1990-04-03", "Merge Source Synthetic"),
                 })
        {
            AssertCode(refused, HttpStatusCode.Conflict, "patients.record_merged");
            Assert.Equal(target, Id(refused, "canonicalPatientId"));
        }

        AssertCode(await WriteAsync(doctor, $"{Patients}/merges/{Id(merged, "mergeId")}/reversal",
            new { reason = "Synthetic: not the same person", expectedTargetVersion = 3 }), HttpStatusCode.OK);
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.patients WHERE id = '{target}' AND identity_status = 'verified' AND current_verification_id = '{targetEvidence}'"));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.patients WHERE id = '{source}' AND record_status = 'active' AND identity_status = 'unverified' AND current_verification_id IS NULL"));
        Assert.Equal(events, await RowsAsync("SELECT v::text FROM patients.patient_identity_verifications v ORDER BY id"));

        // The restored record is confirmed only by its own, new in-person confirmation.
        AssertCode(await ConfirmAsync(doctor, source, Confirmed(await VersionOfAsync(source), "Merge Source Synthetic")), HttpStatusCode.OK);
        Assert.Equal(1, await EventsAsync(source));
        Assert.Equal(1, await EventsAsync(target));
    }
}
