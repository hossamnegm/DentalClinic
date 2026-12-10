using System.Net;
using DentalClinic.Api.Tests.Admin;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Api.Tests.Identity;
using DentalClinic.Modules.Booking.Contracts;
using DentalClinic.Modules.Patients.Admin;
using Npgsql;

namespace DentalClinic.Api.Tests.PatientDirectory;

/// <summary>
/// PR #48 architect-review remediation (Issue #47), synthetic data, real PostgreSQL where a database is involved:
/// whole-cluster booking summaries in bounded batches, no future date of birth and no negative age, registration locks
/// for similar names, exact duplicate acknowledgement, deterministic reversal order and the canonical-pointer guard.
/// "SummaryNow" is Saturday 2030-01-05 12:00 Cairo (10:00 UTC).
/// </summary>
public sealed class DirectoryRemediationTests(PostgresDatabaseFixture database) : IdentityTestBase(database)
{
    private const string Patients = "/api/admin/patients";
    private static readonly DateTime SummaryNow = new(2030, 1, 5, 10, 0, 0, DateTimeKind.Utc);

    private sealed class FakeSummaries(Func<IReadOnlyCollection<Guid>, int, IReadOnlyList<PatientAppointmentSummary>> answer)
        : IPatientAppointmentSummaryReader
    {
        public List<int> Calls { get; } = [];

        public Task<IReadOnlyList<PatientAppointmentSummary>> GetAsync(IReadOnlyCollection<Guid> patientIds, DateTime nowUtc, CancellationToken cancellationToken)
        {
            Calls.Add(patientIds.Count);
            if (patientIds.Count > IPatientAppointmentSummaryReader.MaxPatientsPerCall)
            {
                throw new ArgumentOutOfRangeException(nameof(patientIds)); // Booking's contract
            }

            return Task.FromResult(answer(patientIds, Calls.Count));
        }
    }

    private static List<Guid> Cluster(int size) => [.. Enumerable.Range(1, size).Select(i => new Guid(i, 0, 0, new byte[8]))];

    private static Task<AdminResponse> MergeAsync(AdminBrowser doctor, Guid source, Guid target, int sourceVersion, int targetVersion) =>
        WriteAsync(doctor, $"{Patients}/merges", new
        {
            sourceId = source,
            targetId = target,
            expectedSourceVersion = sourceVersion,
            expectedTargetVersion = targetVersion,
            reason = "Synthetic: same person registered twice",
            comparisonConfirmed = true,
        });

    // ---------------- 1. whole-cluster booking summaries ----------------

    [Theory]
    [InlineData(50, 1)]
    [InlineData(51, 2)]
    [InlineData(120, 3)]
    public async Task Cluster_summaries_cover_every_member_in_bounded_batches_and_aggregate_across_them(int size, int calls)
    {
        var ids = Cluster(size);
        var first = ids[0];
        var last = ids[^1]; // beyond the first batch whenever size > 50
        var reader = new FakeSummaries((batch, _) => [.. batch.Select(id =>
            id == first ? new PatientAppointmentSummary(id, 2, 1, new DateTime(2029, 1, 1), new DateTime(2030, 2, 1), new DateTime(2029, 12, 1))
            : id == last ? new PatientAppointmentSummary(id, 3, 1, new DateTime(2029, 6, 1), new DateTime(2030, 1, 10), new DateTime(2030, 1, 5))
            : new PatientAppointmentSummary(id, 0, 0, null, null, null))]);

        var rows = await PatientAdminEndpoints.ClusterSummariesAsync(ids, reader, SummaryNow, CancellationToken.None);

        Assert.Equal(calls, reader.Calls.Count);
        Assert.All(reader.Calls, c => Assert.InRange(c, 1, IPatientAppointmentSummaryReader.MaxPatientsPerCall));
        Assert.Equal(size, rows!.Count);
        var total = PatientAdminEndpoints.TotalOf(first, rows);
        Assert.Equal(5, total.Appointments);
        Assert.Equal(2, total.Upcoming);
        Assert.Equal(new DateTime(2029, 6, 1), total.LastVisitStartUtc); // the latest visit
        Assert.Equal(new DateTime(2030, 1, 10), total.NextAppointmentStartUtc); // the earliest next appointment
        Assert.Equal(new DateTime(2030, 1, 5), total.LatestCreatedAtUtc); // reversal review sees the last member
    }

    [Fact]
    public async Task A_failed_batch_makes_the_whole_cluster_unavailable_and_cancellation_is_not_swallowed()
    {
        var ids = Cluster(120);
        var failing = new FakeSummaries((batch, call) => call == 2
            ? throw new InvalidOperationException("Booking unavailable")
            : [.. batch.Select(id => new PatientAppointmentSummary(id, 1, 0, null, null, null))]);
        Assert.Null(await PatientAdminEndpoints.ClusterSummariesAsync(ids, failing, SummaryNow, CancellationToken.None));

        var cancelled = new FakeSummaries((_, _) => throw new OperationCanceledException());
        await Assert.ThrowsAsync<OperationCanceledException>(() => PatientAdminEndpoints.ClusterSummariesAsync(ids, cancelled, SummaryNow, CancellationToken.None));
    }

    [Fact]
    public async Task Merge_preview_and_reversal_count_appointments_of_members_beyond_the_first_batch()
    {
        await using var world = await ArrangeAsync();
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"], world.Doctor);
        var target = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(reception, "Big Cluster Target Synthetic", Phone(2)));
        var booked = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(reception, "Big Cluster Booked Synthetic", Phone(1)));
        var other = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(reception, "Big Cluster Other Synthetic", Phone(3)));
        AssertCode(await WriteAsync(reception, "/api/admin/appointments", new
        {
            patientName = "Staff Synthetic", phone = Phone(1), doctorId = world.Doctor, serviceId = world.Service, startAtUtc = Slot(0), patientId = booked,
        }), HttpStatusCode.Created);

        // 60 synthetic members that sort before every real id, so the booked member and the target fall past position 50.
        // Test-only seed: the rows are inserted normally, then marked merged with triggers off (no merge history is faked
        // for them; only the cluster size matters here).
        await ExecuteAsync(
            "INSERT INTO patients.patients (id, full_name, created_at_utc, updated_at_utc, registered_via) " +
            "SELECT ('00000000-0000-7000-8000-' || lpad(g::text, 12, '0'))::uuid, 'Bulk Member Synthetic', now(), now(), 'otp' FROM generate_series(1, 60) g");
        await ExecuteAsync(
            "SET session_replication_role = replica; " +
            $"UPDATE patients.patients SET record_status = 'merged', canonical_patient_id = '{target}' WHERE full_name = 'Bulk Member Synthetic'; " +
            "SET session_replication_role = origin;");
        AssertCode(await MergeAsync(doctor, booked, target, await VersionOfAsync(booked), await VersionOfAsync(target)), HttpStatusCode.Created);

        var preview = await WriteAsync(doctor, $"{Patients}/merge-preview", new { sourceId = other, targetId = target });
        AssertCode(preview, HttpStatusCode.OK);
        var side = preview.Body.RootElement.GetProperty("target");
        Assert.Equal(62, side.GetProperty("clusterIds").GetArrayLength());
        Assert.Equal(1, side.GetProperty("appointments").GetProperty("appointments").GetInt32());
        Assert.Equal(1, side.GetProperty("appointments").GetProperty("upcoming").GetInt32());

        // An appointment of the target filed after the merge: in the reversal's cluster it sorts after the 60 members.
        var merge = Guid.Parse((await RowsAsync($"SELECT id::text FROM patients.patient_merges WHERE source_patient_id = '{booked}'")).Single());
        world.Clock.Advance(TimeSpan.FromMinutes(5));
        AssertCode(await WriteAsync(reception, "/api/admin/appointments", new
        {
            patientName = "Staff Synthetic", phone = Phone(2), doctorId = world.Doctor, serviceId = world.Service, startAtUtc = Slot(1), patientId = target,
        }), HttpStatusCode.Created);
        var reversed = await WriteAsync(doctor, $"{Patients}/merges/{merge}/reversal",
            new { reason = "Synthetic: not the same person", expectedTargetVersion = await VersionOfAsync(target) });
        AssertCode(reversed, HttpStatusCode.OK);
        Assert.True(reversed.Body.RootElement.GetProperty("appointmentsAfterMerge").GetBoolean());
    }

    // ---------------- 2. date of birth and age ----------------

    [Fact]
    public void A_date_of_birth_is_never_after_the_clinic_date_and_without_the_zone_only_a_safely_past_date_passes()
    {
        var today = new DateOnly(2030, 1, 5);
        List<(string, string)> errors = [];

        Assert.Equal((today, "exact"), PatientAdminEndpoints.DateOfBirth("2030-01-05", "exact", today, zoneKnown: true, errors));
        Assert.Empty(errors);
        Assert.Equal((null, null), PatientAdminEndpoints.DateOfBirth("2030-01-06", "exact", today, zoneKnown: true, errors));
        Assert.Single(errors);

        // Zone unavailable: "today" is the UTC date; the clinic date may be one day behind, never more.
        errors.Clear();
        Assert.Equal((null, null), PatientAdminEndpoints.DateOfBirth("2030-01-05", "exact", today, zoneKnown: false, errors));
        Assert.Contains("time zone is unavailable", Assert.Single(errors).Item2, StringComparison.Ordinal);
        errors.Clear();
        Assert.Equal((new DateOnly(2030, 1, 4), "estimated"), PatientAdminEndpoints.DateOfBirth("2030-01-04", "estimated", today, zoneKnown: false, errors));
        Assert.Empty(errors);

        // Unknown stays unknown; a precision alone is refused.
        Assert.Equal((null, null), PatientAdminEndpoints.DateOfBirth(null, null, today, zoneKnown: true, errors));
        Assert.Empty(errors);
        PatientAdminEndpoints.DateOfBirth(" ", "exact", today, zoneKnown: true, errors);
        Assert.Single(errors);
        Assert.Null(PatientAge.Known(new DateOnly(2030, 1, 6), today));
        Assert.Equal(0, PatientAge.Known(today, today));
    }

    [Fact]
    public async Task Registration_and_demographics_refuse_tomorrow_in_the_clinic_zone_including_around_midnight()
    {
        await using var world = await ArrangeAsync();
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);

        AssertCode(await DirectoryApiTests.RegisterAsync(staff, "Tomorrow Synthetic", Phone(1), dob: "2030-01-06"), HttpStatusCode.BadRequest, "patients.invalid_request");
        var id = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(staff, "Today Synthetic", Phone(1), dob: "2030-01-05"));
        AssertCode(await staff.SendAsync(HttpMethod.Put, $"{Patients}/{id}/demographics",
            new { dateOfBirth = "2030-01-06", dobPrecision = "exact", expectedVersion = 1 }), HttpStatusCode.BadRequest, "patients.invalid_request");

        // 22:30 UTC is 00:30 on Sunday in Cairo: the clinic date, not the UTC date, decides. (A new sign-in: the earlier
        // session has expired by then.)
        world.Clock.Advance(TimeSpan.FromHours(12.5));
        using var late = await StaffAsync(world.Factory, "reception.late", ["receptionist"]);
        AssertCode(await late.SendAsync(HttpMethod.Put, $"{Patients}/{id}/demographics",
            new { dateOfBirth = "2030-01-07", dobPrecision = "exact", expectedVersion = 1 }), HttpStatusCode.BadRequest, "patients.invalid_request");
        AssertCode(await late.SendAsync(HttpMethod.Put, $"{Patients}/{id}/demographics",
            new { dateOfBirth = "2030-01-06", dobPrecision = "exact", expectedVersion = 1 }), HttpStatusCode.NoContent);
        Assert.Equal(0, (await late.GetAsync($"{Patients}/{id}/profile")).Body.RootElement.GetProperty("patient").GetProperty("ageYears").GetInt32());
    }

    [Fact]
    public async Task A_stored_future_date_of_birth_never_yields_a_negative_age()
    {
        await using var world = await ArrangeAsync();
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var id = Guid.NewGuid();
        await ExecuteAsync(
            "INSERT INTO patients.patients (id, full_name, created_at_utc, updated_at_utc, registered_via, date_of_birth, dob_precision) " +
            $"VALUES ('{id}', 'Future Born Synthetic', now(), now(), 'otp', DATE '2030-01-06', 'exact')");

        var profile = (await staff.GetAsync($"{Patients}/{id}/profile")).Body.RootElement;
        Assert.Equal(System.Text.Json.JsonValueKind.Null, profile.GetProperty("patient").GetProperty("ageYears").ValueKind);
        Assert.Equal("unavailable", profile.GetProperty("ageStatus").GetString());
        var found = await DirectoryApiTests.SearchAsync(staff, "Future Born");
        Assert.Equal(System.Text.Json.JsonValueKind.Null, found.Body.RootElement.GetProperty("items")[0].GetProperty("ageYears").ValueKind);
    }

    // ---------------- 3. investigation items confirmed as defects ----------------

    [Fact]
    public async Task Concurrent_registrations_of_similar_names_sharing_a_birth_date_or_phone_digits_see_each_other()
    {
        await using var world = await ArrangeAsync();
        using var one = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var two = await StaffAsync(world.Factory, "reception.two", ["receptionist"]);

        var byBirth = await Task.WhenAll(
            DirectoryApiTests.RegisterAsync(one, "Ahmed Aly Synthetic", email: "one@example.invalid", dob: "1991-02-03"),
            DirectoryApiTests.RegisterAsync(two, "Ahmad Aly Synthetic", email: "two@example.invalid", dob: "1991-02-03"));
        Assert.Single(byBirth, r => r.Status == HttpStatusCode.Created);
        Assert.Contains("similar_name_dob",
            Strings(Assert.Single(byBirth, r => r.Code == "patients.duplicate_candidates").Body.RootElement.GetProperty("candidates")[0], "rules"));

        // Different numbers, same last six digits.
        var bySuffix = await Task.WhenAll(
            DirectoryApiTests.RegisterAsync(one, "Suffix Race Synthetic", "+15550100001"),
            DirectoryApiTests.RegisterAsync(two, "Suffix Racer Synthetic", "+15559100001"));
        Assert.Single(bySuffix, r => r.Status == HttpStatusCode.Created);
        Assert.Contains("similar_name_phone_suffix",
            Strings(Assert.Single(bySuffix, r => r.Code == "patients.duplicate_candidates").Body.RootElement.GetProperty("candidates")[0], "rules"));
    }

    [Fact]
    public async Task The_acknowledgement_must_name_exactly_the_current_candidates()
    {
        await using var world = await ArrangeAsync();
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var first = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(staff, "Exact Ack Synthetic", email: "a@example.invalid", dob: "1980-07-08"));

        var extra = await DirectoryApiTests.RegisterAsync(staff, "Exact Ack Synthetic", email: "b@example.invalid", dob: "1980-07-08", acknowledged: [first, Guid.NewGuid()]);
        AssertCode(extra, HttpStatusCode.Conflict, "patients.duplicate_candidates");
        Assert.Equal(first, Assert.Single(extra.Body.RootElement.GetProperty("candidates").EnumerateArray()).GetProperty("id").GetGuid());
        AssertCode(await DirectoryApiTests.RegisterAsync(staff, "Exact Ack Synthetic", email: "b@example.invalid", dob: "1980-07-08", acknowledged: [first]),
            HttpStatusCode.Created);

        // Nothing to acknowledge: a stale acknowledgement neither blocks nor links anything.
        AssertCode(await DirectoryApiTests.RegisterAsync(staff, "Unrelated Synthetic", Phone(4), acknowledged: [Guid.NewGuid()]), HttpStatusCode.Created);
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.patient_merges"));
    }

    [Fact]
    public async Task With_identical_merge_times_exactly_one_merge_into_a_record_is_reversible_at_a_time()
    {
        await using var world = await ArrangeAsync(); // the clock does not move: both merges carry the same time
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"], world.Doctor);
        var target = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(reception, "Same Time Target Synthetic", Phone(1)));
        var a = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(reception, "Same Time A Synthetic", Phone(2)));
        var b = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(reception, "Same Time B Synthetic", Phone(3)));
        var first = (await MergeAsync(doctor, a, target, 1, 1)).Body.RootElement.GetProperty("mergeId").GetGuid();
        var second = (await MergeAsync(doctor, b, target, 1, await VersionOfAsync(target))).Body.RootElement.GetProperty("mergeId").GetGuid();
        Assert.Equal(1, await ScalarAsync("SELECT count(DISTINCT merged_at_utc) FROM patients.patient_merges"));

        var merges = (await reception.GetAsync($"{Patients}/{target}/profile")).Body.RootElement.GetProperty("merges").EnumerateArray().ToList();
        Assert.Equal(second, Assert.Single(merges, m => m.GetProperty("reversible").GetBoolean()).GetProperty("id").GetGuid());
        AssertCode(await WriteAsync(doctor, $"{Patients}/merges/{first}/reversal", new { reason = "x", expectedTargetVersion = await VersionOfAsync(target) }),
            HttpStatusCode.Conflict, "patients.merge_not_reversible");
        AssertCode(await WriteAsync(doctor, $"{Patients}/merges/{second}/reversal", new { reason = "x", expectedTargetVersion = await VersionOfAsync(target) }),
            HttpStatusCode.OK);
        AssertCode(await WriteAsync(doctor, $"{Patients}/merges/{first}/reversal", new { reason = "x", expectedTargetVersion = await VersionOfAsync(target) }),
            HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_database_moves_a_canonical_pointer_only_where_a_merge_listing_the_record_points()
    {
        await using var world = await ArrangeAsync();
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"], world.Doctor);
        var source = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(reception, "Pointer Source Synthetic", Phone(1)));
        var target = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(reception, "Pointer Target Synthetic", Phone(2)));
        var unrelated = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(reception, "Pointer Unrelated Synthetic", Phone(3)));
        AssertCode(await MergeAsync(doctor, source, target, 1, 1), HttpStatusCode.Created);

        // The source was listed in a merge, but that merge points at the target, not at an unrelated record.
        var refused = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecuteAsync($"UPDATE patients.patients SET canonical_patient_id = '{unrelated}' WHERE id = '{source}'"));
        Assert.Equal(PostgresErrorCodes.RestrictViolation, refused.SqlState);
        Assert.Equal([target.ToString()], await RowsAsync($"SELECT canonical_patient_id::text FROM patients.patients WHERE id = '{source}'"));
    }
}
