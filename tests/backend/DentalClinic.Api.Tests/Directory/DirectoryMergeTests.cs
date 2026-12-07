using System.Net;
using DentalClinic.Api.Tests.Admin;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Api.Tests.Identity;

namespace DentalClinic.Api.Tests.PatientDirectory;

/// <summary>
/// AC-PAT-09 (Issue #47, OD-AUTH-05): doctor-only controlled merge and reversal on real PostgreSQL. A merge moves no row,
/// widens no grant, freezes the source, and the latest merge reverses with later target rows listed.
/// </summary>
public sealed class DirectoryMergeTests(PostgresDatabaseFixture database) : IdentityTestBase(database)
{
    private const string Patients = "/api/admin/patients";

    private const string Untouched =
        "SELECT concat_ws('|', (SELECT string_agg(id || ':' || patient_id || ':' || version, ',' ORDER BY id) FROM booking.appointments), " +
        "(SELECT count(*) FROM booking.appointment_subjects), (SELECT count(*) FROM booking.appointment_history), " +
        "(SELECT string_agg(id || ':' || patient_id || ':' || coalesce(revoked_at_utc::text, '-'), ',' ORDER BY id) FROM patients.channel_grants), " +
        "(SELECT string_agg(id || ':' || patient_id, ',' ORDER BY id) FROM patients.verification_proofs), " +
        "(SELECT string_agg(id || ':' || patient_id || ':' || coalesce(ended_at_utc::text, '-'), ',' ORDER BY id) FROM patients.contact_points))";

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

    private Task<AdminResponse> ReverseAsync(AdminBrowser doctor, Guid merge, int targetVersion) =>
        WriteAsync(doctor, $"{Patients}/merges/{merge}/reversal", new { reason = "Synthetic: not the same person", expectedTargetVersion = targetVersion });

    private async Task<string> StaffBookingAsync(AdminBrowser staff, World world, Guid patient, string phone, int slot)
    {
        var booked = await WriteAsync(staff, "/api/admin/appointments", new
        {
            patientName = "Staff Synthetic", phone, doctorId = world.Doctor, serviceId = world.Service, startAtUtc = Slot(slot), patientId = patient,
        });
        AssertCode(booked, HttpStatusCode.Created);
        return booked.Body.RootElement.GetProperty("reference").GetString()!;
    }

    [Fact]
    public async Task Merge_is_doctor_only_moves_no_row_widens_no_grant_freezes_the_source_and_reverses()
    {
        await using var world = await ArrangeAsync();
        var sourceReference = await BookedReferenceAsync(world, Phone(1), "Merge Source Synthetic", Slot(0));
        var source = await PatientOfAsync(sourceReference);
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var admin = await StaffAsync(world.Factory, "admin.one", ["clinic_admin"]);
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"], world.Doctor);
        var target = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(reception, "Merge Target Synthetic", Phone(2)));
        var targetReference = await StaffBookingAsync(reception, world, target, Phone(2), 1);

        foreach (var who in new[] { reception, admin })
        {
            AssertCode(await WriteAsync(who, $"{Patients}/merge-preview", new { sourceId = source, targetId = target }), HttpStatusCode.Forbidden, "auth.forbidden");
            AssertCode(await MergeAsync(who, source, target, 1, 1), HttpStatusCode.Forbidden, "auth.forbidden");
        }

        var preview = await WriteAsync(doctor, $"{Patients}/merge-preview", new { sourceId = source, targetId = target });
        AssertCode(preview, HttpStatusCode.OK);
        Assert.Equal(1, preview.Body.RootElement.GetProperty("source").GetProperty("appointments").GetProperty("appointments").GetInt32());
        AssertCode(await MergeAsync(doctor, source, source, 1, 1), HttpStatusCode.Conflict, "patients.merge_not_allowed");
        AssertCode(await WriteAsync(doctor, $"{Patients}/merges", new { sourceId = source, targetId = target, expectedSourceVersion = 1, expectedTargetVersion = 1, reason = "x" }),
            HttpStatusCode.BadRequest, "patients.invalid_request"); // comparison not confirmed
        AssertCode(await MergeAsync(doctor, source, target, 1, 9), HttpStatusCode.Conflict, "patients.version_mismatch");

        var before = await RowsAsync(Untouched);
        var merged = await MergeAsync(doctor, source, target, 1, 1);
        AssertCode(merged, HttpStatusCode.Created);
        var merge = merged.Body.RootElement.GetProperty("mergeId").GetGuid();

        // Nothing moved, nothing copied: appointments, subjects, history, grants, proofs and contacts are identical.
        Assert.Equal(before, await RowsAsync(Untouched));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.patients WHERE id = '{source}' AND record_status = 'merged' AND canonical_patient_id = '{target}'"));
        var profile = (await reception.GetAsync($"{Patients}/{target}/profile")).Body.RootElement;
        Assert.Equal(source, profile.GetProperty("clusterMembers")[0].GetProperty("id").GetGuid());
        Assert.DoesNotContain(Phone(1), Strings(profile, "selfServicePhones")); // the source's grant is not copied

        // The source's name and phone still find the person: the surviving record answers.
        foreach (var query in new[] { "Merge Source", Phone(1) })
        {
            var found = await WriteAsync(reception, $"{Patients}/search", new { query });
            AssertCode(found, HttpStatusCode.OK);
            Assert.Equal(target, Assert.Single(found.Body.RootElement.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        }

        // No grant widening: the source's phone still cannot manage the target's booking, but keeps its own booking.
        var (crossStatus, _) = await LookupAsync(world, targetReference, await ManagementTokenAsync(world, Phone(1), targetReference));
        Assert.NotEqual(HttpStatusCode.OK, crossStatus);
        var (ownStatus, _) = await LookupAsync(world, sourceReference, await ManagementTokenAsync(world, Phone(1), sourceReference));
        Assert.Equal(HttpStatusCode.OK, ownStatus);

        // The source is frozen: no edit, contact, relationship, name correction, phone change or new booking.
        var sourceVersion = await VersionOfAsync(source);
        AssertCode(await reception.SendAsync(HttpMethod.Put, $"{Patients}/{source}/demographics", new { email = "x@example.invalid", expectedVersion = sourceVersion }),
            HttpStatusCode.Conflict, "patients.record_merged");
        var refusedEdit = await WriteAsync(reception, $"{Patients}/{source}/contacts", new { phone = Phone(7), expectedVersion = sourceVersion });
        AssertCode(refusedEdit, HttpStatusCode.Conflict, "patients.record_merged");
        Assert.Equal(target, refusedEdit.Body.RootElement.GetProperty("canonicalPatientId").GetGuid());
        AssertCode(await WriteAsync(reception, $"{Patients}/{target}/relationships", new { kind = "sibling", relatedPatientId = source, expectedVersion = await VersionOfAsync(target) }),
            HttpStatusCode.Conflict, "patients.record_merged");
        AssertCode(await WriteAsync(reception, $"{Patients}/{source}/name-correction",
            new { newName = "Renamed Synthetic", reason = "x", expectedVersion = sourceVersion, confirmedInPerson = true }), HttpStatusCode.Conflict, "patients.record_merged");
        AssertCode(await ChangePhoneAsync(reception, source, Phone(1), Phone(6)), HttpStatusCode.Conflict, "patients.record_merged");
        AssertCode(await WriteAsync(reception, "/api/admin/appointments", new
        {
            patientName = "Staff Synthetic", phone = Phone(1), doctorId = world.Doctor, serviceId = world.Service, startAtUtc = Slot(3), patientId = source,
        }), HttpStatusCode.Conflict, "patients.record_merged");
        var (onlineStatus, _) = await BookAsync(world, await BookingTokenAsync(world, Phone(1), "Merge Source Synthetic"), Slot(4));
        Assert.NotEqual(HttpStatusCode.Created, onlineStatus);
        Assert.Equal(2, await ScalarAsync("SELECT count(*) FROM booking.appointments"));
        AssertCode(await MergeAsync(doctor, target, source, await VersionOfAsync(target), sourceVersion), HttpStatusCode.Conflict, "patients.record_merged");

        // Something the target gains after the merge stays there and is listed by the reversal.
        AssertCode(await WriteAsync(reception, $"{Patients}/{target}/contacts", new { phone = Phone(5), expectedVersion = await VersionOfAsync(target) }), HttpStatusCode.NoContent);
        AssertCode(await ReverseAsync(doctor, merge, 1), HttpStatusCode.Conflict, "patients.version_mismatch");
        AssertCode(await ReverseAsync(reception, merge, await VersionOfAsync(target)), HttpStatusCode.Forbidden, "auth.forbidden");
        var reversed = await ReverseAsync(doctor, merge, await VersionOfAsync(target));
        AssertCode(reversed, HttpStatusCode.OK);
        Assert.Single(reversed.Body.RootElement.GetProperty("laterTargetChanges").EnumerateArray(), c => c.GetString()!.StartsWith("contact:", StringComparison.Ordinal));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.patients WHERE id = '{source}' AND record_status = 'active' AND canonical_patient_id = id"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.patient_merges WHERE id = '{merge}' AND reversed_at_utc IS NOT NULL"));
        AssertCode(await ReverseAsync(doctor, merge, await VersionOfAsync(target)), HttpStatusCode.Conflict, "patients.merge_not_reversible");
        Assert.Equal(["merge_source", "merge_target", "merge_reversal_source", "merge_reversal_target"], await RowsAsync(
            "SELECT detail FROM identity_access.access_audit WHERE detail LIKE 'merge_%' AND detail <> 'merge_preview' ORDER BY occurred_at_utc, detail"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit a WHERE row_to_json(a)::text LIKE '%Synthetic%'"));
    }

    [Fact]
    public async Task Opposite_concurrent_merges_let_exactly_one_win_and_never_form_a_cycle()
    {
        await using var world = await ArrangeAsync();
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var one = await StaffAsync(world.Factory, "doctor.one", ["doctor"], world.Doctor);
        using var two = await StaffAsync(world.Factory, "doctor.two", ["doctor"]);
        var a = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(reception, "Cycle A Synthetic", Phone(1)));
        var b = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(reception, "Cycle B Synthetic", Phone(2)));

        var results = await Task.WhenAll(MergeAsync(one, a, b, 1, 1), MergeAsync(two, b, a, 1, 1));

        Assert.Single(results, r => r.Status == HttpStatusCode.Created);
        Assert.Single(results, r => r.Code is "patients.record_merged" or "patients.version_mismatch");
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.patients WHERE record_status = 'merged'"));
        Assert.Equal(0, await ScalarAsync(
            "SELECT count(*) FROM patients.patients p JOIN patients.patients c ON c.id = p.canonical_patient_id WHERE c.record_status = 'merged'"));
    }

    [Fact]
    public async Task A_cluster_follows_its_root_and_reversal_restores_the_earlier_merge()
    {
        await using var world = await ArrangeAsync();
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"], world.Doctor);
        var a = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(reception, "Chain A Synthetic", Phone(1)));
        var b = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(reception, "Chain B Synthetic", Phone(2)));
        var c = DirectoryApiTests.IdOf(await DirectoryApiTests.RegisterAsync(reception, "Chain C Synthetic", Phone(3)));

        var first = (await MergeAsync(doctor, c, a, 1, 1)).Body.RootElement.GetProperty("mergeId").GetGuid();
        var second = (await MergeAsync(doctor, a, b, await VersionOfAsync(a), 1)).Body.RootElement.GetProperty("mergeId").GetGuid();
        Assert.Equal(2, await ScalarAsync($"SELECT count(*) FROM patients.patients WHERE canonical_patient_id = '{b}' AND id <> '{b}'"));

        // The earlier merge is no longer the latest into a current record.
        AssertCode(await ReverseAsync(doctor, first, await VersionOfAsync(a)), HttpStatusCode.Conflict, "patients.merge_not_reversible");
        AssertCode(await ReverseAsync(doctor, second, await VersionOfAsync(b)), HttpStatusCode.OK);
        Assert.Equal([a.ToString()], await RowsAsync($"SELECT canonical_patient_id::text FROM patients.patients WHERE id = '{c}'"));
        Assert.Equal(["active"], await RowsAsync($"SELECT record_status FROM patients.patients WHERE id = '{a}'"));
        AssertCode(await ReverseAsync(doctor, first, await VersionOfAsync(a)), HttpStatusCode.OK);
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.patients WHERE canonical_patient_id <> id"));
    }
}
