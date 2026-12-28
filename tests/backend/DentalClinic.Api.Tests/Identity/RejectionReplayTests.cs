using System.Net;
using DentalClinic.Api.Tests.Admin;
using DentalClinic.Api.Tests.Database;
using Npgsql;

namespace DentalClinic.Api.Tests.Identity;

/// <summary>
/// AC-VER-15 for rejections (PR #53 review, finding 3): a replay returns exactly the review case its rejection opened or
/// re-occurred on, read from the rejection's own evidence row, never inferred from cases and timestamps.
/// </summary>
public sealed class RejectionReplayTests(PostgresDatabaseFixture database) : ConfirmationTestBase(database)
{
    private static Guid CaseOf(AdminResponse response) => response.Body.RootElement.GetProperty("reviewCaseId").GetGuid();

    private static Guid EventOf(AdminResponse response) => response.Body.RootElement.GetProperty("eventId").GetGuid();

    private static bool Replayed(AdminResponse response) => response.Body.RootElement.GetProperty("replayed").GetBoolean();

    [Fact]
    public async Task Replay_returns_its_own_case_after_resolution_a_later_case_and_identical_timestamps()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        var patient = await RecordAsync(doctor, 1);

        var first = await RejectAsync(doctor, patient, 1, key: "reject-synthetic-0001");
        AssertCode(first, HttpStatusCode.OK);
        AssertCode(await ResolveCaseAsync(doctor, CaseOf(first), 1), HttpStatusCode.NoContent);
        var second = await RejectAsync(doctor, patient, 2, "different_person", key: "reject-synthetic-0002");
        AssertCode(second, HttpStatusCode.OK);
        var third = await RejectAsync(doctor, patient, 3, key: "reject-synthetic-0003");
        AssertCode(third, HttpStatusCode.OK);
        Assert.NotEqual(CaseOf(first), CaseOf(second)); // the first case was resolved: a later case was opened
        Assert.Equal(CaseOf(second), CaseOf(third)); // another occurrence of the open case
        // The manual clock never moved: both cases and all three events carry one instant.
        Assert.Equal(1, await ScalarAsync($"SELECT count(DISTINCT opened_at_utc) FROM patients.review_cases WHERE patient_id = '{patient}'"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(DISTINCT created_at_utc) FROM patients.patient_identity_verifications WHERE patient_id = '{patient}'"));

        foreach (var (original, reasonCode, key, version) in new[]
                 {
                     (first, "details_mismatch", "reject-synthetic-0001", 1),
                     (second, "different_person", "reject-synthetic-0002", 2),
                     (third, "details_mismatch", "reject-synthetic-0003", 3),
                 })
        {
            var replay = await RejectAsync(doctor, patient, version, reasonCode, key: key);
            AssertCode(replay, HttpStatusCode.OK);
            Assert.True(Replayed(replay));
            Assert.Equal(EventOf(original), EventOf(replay));
            Assert.Equal(CaseOf(original), CaseOf(replay));
            Assert.Equal(version + 1, replay.Body.RootElement.GetProperty("version").GetInt32());
        }

        Assert.Equal(3, await EventsAsync(patient));
        Assert.Equal(2, await ScalarAsync($"SELECT count(*) FROM patients.review_cases WHERE patient_id = '{patient}'"));
    }

    [Fact]
    public async Task Replay_after_later_record_changes_returns_the_original_result()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        var patient = await RecordAsync(doctor, 1);
        const string key = "reject-synthetic-0010";
        var first = await RejectAsync(doctor, patient, 1, key: key);
        AssertCode(first, HttpStatusCode.OK);

        AssertCode(await ResolveCaseAsync(doctor, CaseOf(first), 1), HttpStatusCode.NoContent);
        AssertCode(await DemographicsAsync(doctor, patient, 2, email: "synthetic.later@example.test"), HttpStatusCode.NoContent);
        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(3)), HttpStatusCode.OK);
        AssertCode(await CorrectAsync(doctor, patient, 4, "1990-04-03"), HttpStatusCode.OK);
        AssertCode(await RevokeConfirmationAsync(doctor, patient, 5), HttpStatusCode.OK);
        var later = await RejectAsync(doctor, patient, 6, key: "reject-synthetic-0011");
        AssertCode(later, HttpStatusCode.OK);

        var replay = await RejectAsync(doctor, patient, 1, key: key);
        AssertCode(replay, HttpStatusCode.OK);
        Assert.True(Replayed(replay));
        Assert.Equal(EventOf(first), EventOf(replay));
        Assert.Equal(CaseOf(first), CaseOf(replay));
        Assert.NotEqual(CaseOf(later), CaseOf(replay));
        Assert.Equal(2, replay.Body.RootElement.GetProperty("version").GetInt32());
        Assert.Equal("unverified", replay.Body.RootElement.GetProperty("identityStatus").GetString());
        Assert.Equal(7, await VersionOfAsync(patient));
        Assert.Equal(5, await EventsAsync(patient));
    }

    [Fact]
    public async Task The_same_key_for_another_operation_record_or_body_is_refused_and_writes_nothing()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        var patient = await RecordAsync(doctor, 1);
        var other = await RecordAsync(doctor, 2, "Synthetic Other");
        const string key = "reject-synthetic-0020";
        AssertCode(await RejectAsync(doctor, patient, 1, key: key), HttpStatusCode.OK);
        const string state =
            "SELECT concat_ws('|', (SELECT count(*) FROM patients.patient_identity_verifications), (SELECT count(*) FROM patients.review_cases), " +
            "(SELECT sum(occurrences) FROM patients.review_cases), (SELECT string_agg(id || ':' || version, ',' ORDER BY id) FROM patients.patients), " +
            "(SELECT count(*) FROM patients.patient_revisions))";
        var before = await RowsAsync(state);

        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(1), key), HttpStatusCode.Conflict, "patients.idempotency_conflict");
        AssertCode(await WriteAsync(doctor, $"{Patients}/{patient}/identity-verification/revocation", new { expectedVersion = 1, reason = "Synthetic" }, key),
            HttpStatusCode.Conflict, "patients.idempotency_conflict");
        AssertCode(await RejectAsync(doctor, other, 1, key: key), HttpStatusCode.Conflict, "patients.idempotency_conflict");
        AssertCode(await RejectAsync(doctor, patient, 1, "different_person", key: key), HttpStatusCode.Conflict, "patients.idempotency_conflict");
        AssertCode(await RejectAsync(doctor, patient, 1, note: "Synthetic: another note", key: key), HttpStatusCode.Conflict, "patients.idempotency_conflict");
        AssertCode(await RejectAsync(doctor, patient, 2, key: key), HttpStatusCode.Conflict, "patients.idempotency_conflict");
        Assert.Equal(before, await RowsAsync(state));

        // A confirmation's key is not replayed as a rejection either.
        AssertCode(await ConfirmAsync(doctor, other, Confirmed(1, "Synthetic Other"), "confirm-synthetic-0021"), HttpStatusCode.OK);
        var confirmedState = await RowsAsync(state);
        AssertCode(await RejectAsync(doctor, other, 2, key: "confirm-synthetic-0021"), HttpStatusCode.Conflict, "patients.idempotency_conflict");
        Assert.Equal(confirmedState, await RowsAsync(state));
    }

    [Fact]
    public async Task Concurrent_identical_rejections_write_one_event_and_one_case_and_answer_alike()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        var patient = await RecordAsync(doctor, 1);
        const string key = "reject-synthetic-0030";

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => RejectAsync(doctor, patient, 1, key: key)));

        Assert.All(results, r => AssertCode(r, HttpStatusCode.OK));
        Assert.Single(results.Select(EventOf).Distinct());
        Assert.Single(results.Select(CaseOf).Distinct());
        Assert.Equal(1, results.Count(r => !Replayed(r)));
        Assert.Equal(1, await EventsAsync(patient));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.review_cases WHERE patient_id = '{patient}' AND occurrences = 1 AND id = '{CaseOf(results[0])}'"));
        Assert.Equal(2, await VersionOfAsync(patient));
    }

    [Fact]
    public async Task The_database_requires_each_rejection_to_name_the_mismatch_case_of_its_own_record()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        var patient = await RecordAsync(doctor, 1);
        var other = await RecordAsync(doctor, 2, "Synthetic Other");
        var confirmed = await RecordAsync(doctor, 3, "Synthetic Confirmed Third");
        var own = CaseOf(await RejectAsync(doctor, patient, 1));
        var foreign = CaseOf(await RejectAsync(doctor, other, 1));
        AssertCode(await ConfirmAsync(doctor, confirmed, Confirmed(1, "Synthetic Confirmed Third")), HttpStatusCode.OK);

        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.patient_identity_verifications WHERE patient_id = '{patient}' AND action = 'rejected' AND review_case_id = '{own}'"));
        Assert.Equal(0, await ScalarAsync(
            "SELECT count(*) FROM patients.patient_identity_verifications v LEFT JOIN patients.review_cases c ON c.id = v.review_case_id " +
            "WHERE (v.action = 'rejected') <> (c.id IS NOT NULL AND c.patient_id = v.patient_id AND c.kind = 'verification_mismatch')"));
        var before = await RowsAsync("SELECT v::text FROM patients.patient_identity_verifications v ORDER BY id");

        const string columns = "INSERT INTO patients.patient_identity_verifications (id, patient_id, patient_version, action, reason_code, actor_staff_id, created_at_utc, review_case_id) VALUES ";
        string Settled(Guid? reviewCase) =>
            $"{columns} (gen_random_uuid(), '{patient}', 3, 'rejected', 'details_mismatch', gen_random_uuid(), now(), {(reviewCase is null ? "NULL" : $"'{reviewCase}'")}); " +
            $"INSERT INTO patients.patient_revisions (patient_id, version, action, snapshot, changed_by_staff_id, changed_at_utc) VALUES ('{patient}', 3, 'identity_rejected', '{{}}', gen_random_uuid(), now()); " +
            $"UPDATE patients.patients SET version = 3 WHERE id = '{patient}'";

        var missing = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(Settled(null)));
        Assert.Equal(("23514", "ck_identity_verifications_review_case"), (missing.SqlState, missing.ConstraintName));
        var linkedRevocation = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            "INSERT INTO patients.patient_identity_verifications (id, patient_id, patient_version, action, reason, actor_staff_id, created_at_utc, review_case_id) " +
            $"VALUES (gen_random_uuid(), '{patient}', 3, 'revoked', 'Synthetic', gen_random_uuid(), now(), '{own}')"));
        Assert.Equal(("23514", "ck_identity_verifications_review_case"), (linkedRevocation.SqlState, linkedRevocation.ConstraintName));
        var foreignCase = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(Settled(foreign)));
        Assert.Contains("mismatch case of its record", foreignCase.MessageText, StringComparison.Ordinal);
        var unknownCase = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(Settled(Guid.NewGuid())));
        Assert.True(unknownCase.SqlState is "23503" or "23001", $"{unknownCase.SqlState} {unknownCase.MessageText}");

        Assert.Equal(before, await RowsAsync("SELECT v::text FROM patients.patient_identity_verifications v ORDER BY id"));
        Assert.Equal(2, await VersionOfAsync(patient));
    }
}
