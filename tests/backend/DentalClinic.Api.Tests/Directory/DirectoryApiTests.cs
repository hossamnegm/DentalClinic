using System.Net;
using System.Text.Json;
using DentalClinic.Api.Tests.Admin;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Api.Tests.Identity;
using DentalClinic.Modules.Patients.Admin;
using Microsoft.Extensions.DependencyInjection;

namespace DentalClinic.Api.Tests.PatientDirectory;

/// <summary>
/// EDHR-002C (Issue #47) on real PostgreSQL with synthetic data: AC-PAT-02, 03, 04, 05, 06, 07, 08, 10 in the approved
/// nonclinical scope. "Now" is Saturday 2030-01-05 12:00 Cairo.
/// </summary>
public sealed class DirectoryApiTests(PostgresDatabaseFixture database) : IdentityTestBase(database)
{
    private const string Patients = "/api/admin/patients";

    internal static Task<AdminResponse> RegisterAsync(
        AdminBrowser staff, string name, string? phone = null, string? email = null, string? dob = null, string? precision = null,
        Guid[]? acknowledged = null, string? key = null, string? address = null) =>
        WriteAsync(staff, Patients, new
        {
            fullName = name,
            phone,
            email,
            dateOfBirth = dob,
            dobPrecision = dob is null ? null : precision ?? "exact",
            address,
            acknowledgedCandidateIds = acknowledged,
        }, key);

    internal static Guid IdOf(AdminResponse response) => response.Body.RootElement.GetProperty("patientId").GetGuid();

    internal static Task<AdminResponse> SearchAsync(AdminBrowser staff, string query, string? status = null, string? cursor = null, int? limit = null) =>
        staff.SendAsync(HttpMethod.Post, $"{Patients}/search", new { query, status, cursor, limit });

    private static List<string> Names(AdminResponse page) =>
        [.. page.Body.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("fullName").GetString()!)];

    [Fact]
    public async Task Registration_needs_a_name_and_a_contact_replays_by_key_and_grants_nothing()
    {
        await using var world = await ArrangeAsync();
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var owner = await StaffAsync(world.Factory, "owner.only", ["owner"]);

        AssertCode(await RegisterAsync(staff, "x", Phone(1)), HttpStatusCode.BadRequest, "patients.invalid_request");
        AssertCode(await RegisterAsync(staff, "No Contact Synthetic"), HttpStatusCode.BadRequest, "patients.invalid_request");
        AssertCode(await RegisterAsync(staff, "Future Synthetic", Phone(1), dob: "2031-01-01"), HttpStatusCode.BadRequest, "patients.invalid_request");
        AssertCode(await staff.SendAsync(HttpMethod.Post, Patients, new { fullName = "No Key Synthetic", phone = Phone(1) }),
            HttpStatusCode.BadRequest, "patients.invalid_request");
        AssertCode(await RegisterAsync(owner, "Owner Synthetic", Phone(1)), HttpStatusCode.Forbidden, "auth.forbidden");
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.patients"));

        const string key = "registration-key-0001";
        var created = await RegisterAsync(staff, "Registered Synthetic", Phone(1), key: key, address: "Synthetic street 1");
        AssertCode(created, HttpStatusCode.Created);
        var id = IdOf(created);
        var replay = await RegisterAsync(staff, "Registered Synthetic", Phone(1), key: key, address: "Synthetic street 1");
        AssertCode(replay, HttpStatusCode.OK);
        Assert.Equal(id, IdOf(replay));
        Assert.True(replay.Body.RootElement.GetProperty("replayed").GetBoolean());
        AssertCode(await RegisterAsync(staff, "Other Synthetic", Phone(1), key: key), HttpStatusCode.Conflict, "patients.idempotency_key_reused");

        // A contact only: no online self-service, no legacy anchor, unverified, record number, revision 1.
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.patients WHERE id = '{id}' AND phone_e164 IS NULL AND identity_status = 'unverified' AND registered_via = 'staff' AND record_number LIKE 'P-%'"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.contact_points WHERE patient_id = '{id}' AND is_primary"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.channel_grants"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.patient_revisions WHERE patient_id = '{id}' AND version = 1 AND action = 'registered'"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM identity_access.access_audit WHERE detail = 'patient_register' AND resource_id = '{id}'"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit a WHERE row_to_json(a)::text LIKE '%Synthetic%' OR row_to_json(a)::text LIKE '%5550100%'"));

        // Before phone-sharing activation a held phone is not attached to a second record, acknowledged or not.
        AssertCode(await RegisterAsync(staff, "Second Synthetic", Phone(1), acknowledged: [id]), HttpStatusCode.Conflict, "patients.phone_sharing_not_enabled");
        // An email alone is a valid contact.
        AssertCode(await RegisterAsync(staff, "Email Synthetic", email: "synthetic@example.invalid"), HttpStatusCode.Created);
    }

    [Fact]
    public async Task Duplicate_candidates_must_be_acknowledged_exactly_and_a_new_candidate_is_returned_again()
    {
        await using var world = await ArrangeAsync();
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var first = IdOf(await RegisterAsync(staff, "أحمد محمد علي", email: "a@example.invalid", dob: "1990-03-04"));

        // Arabic variant + same date of birth: a candidate, never linked automatically.
        var refused = await RegisterAsync(staff, "احمد محمد علي", email: "b@example.invalid", dob: "1990-03-04");
        AssertCode(refused, HttpStatusCode.Conflict, "patients.duplicate_candidates");
        var candidate = refused.Body.RootElement.GetProperty("candidates").EnumerateArray().Single();
        Assert.Equal(first, candidate.GetProperty("id").GetGuid());
        Assert.Equal(["similar_name_dob"], Strings(candidate, "rules"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM identity_access.access_audit WHERE detail = 'duplicate_candidates' AND resource_id = '{first}'"));

        var second = IdOf(await RegisterAsync(staff, "احمد محمد علي", email: "b@example.invalid", dob: "1990-03-04", acknowledged: [first]));

        // Acknowledging only the first is no longer enough: the second record is a new candidate.
        var again = await RegisterAsync(staff, "أحمد محمد على", email: "c@example.invalid", dob: "1990-03-04", acknowledged: [first]);
        AssertCode(again, HttpStatusCode.Conflict, "patients.duplicate_candidates");
        Assert.Equal(new[] { first, second }.Order(), again.Body.RootElement.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("id").GetGuid()).Order());
        AssertCode(await RegisterAsync(staff, "أحمد محمد على", email: "c@example.invalid", dob: "1990-03-04", acknowledged: [first, second]), HttpStatusCode.Created);

        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.patient_relationships"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.patient_merges"));
        Assert.Equal(3, await ScalarAsync("SELECT count(*) FROM patients.patients WHERE canonical_patient_id = id AND record_status = 'active'"));
    }

    [Fact]
    public async Task Concurrent_registrations_of_one_phone_see_each_other_before_and_after_activation()
    {
        await using var world = await ArrangeAsync();
        using var one = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var two = await StaffAsync(world.Factory, "reception.two", ["receptionist"]);

        var before = await Task.WhenAll(RegisterAsync(one, "Race One Synthetic", Phone(1)), RegisterAsync(two, "Race Two Synthetic", Phone(1)));
        Assert.Single(before, r => r.Status == HttpStatusCode.Created);
        Assert.Single(before, r => r.Code == "patients.phone_sharing_not_enabled");

        await ActivateSharingAsync();
        var after = await Task.WhenAll(RegisterAsync(one, "Race Three Synthetic", Phone(2)), RegisterAsync(two, "Race Four Synthetic", Phone(2)));
        Assert.Single(after, r => r.Status == HttpStatusCode.Created);
        var loser = Assert.Single(after, r => r.Code == "patients.duplicate_candidates");
        Assert.Contains("same_phone", Strings(loser.Body.RootElement.GetProperty("candidates")[0], "rules"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.contact_points WHERE value = '{Phone(2)}'"));
    }

    [Fact]
    public async Task Search_folds_Arabic_refuses_short_terms_pages_by_keyset_without_total_and_keeps_terms_out_of_the_audit()
    {
        await using var world = await ArrangeAsync();
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var ahmed = IdOf(await RegisterAsync(staff, "أحمد مُحَمَّد", Phone(1)));
        await RegisterAsync(staff, "Synthetic Alpha", Phone(2));
        await RegisterAsync(staff, "Synthetic Beta", Phone(3));
        await RegisterAsync(staff, "Synthetic Delta", Phone(4));

        var arabic = await SearchAsync(staff, "احمد محمد");
        AssertCode(arabic, HttpStatusCode.OK);
        Assert.Equal(["أحمد مُحَمَّد"], Names(arabic));
        Assert.Equal(new[] { "items", "matchedBy", "nextCursor", "ageUnavailable" }.Order(StringComparer.Ordinal),
            arabic.Body.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

        AssertCode(await SearchAsync(staff, "ا"), HttpStatusCode.BadRequest, "patients.invalid_search");
        AssertCode(await SearchAsync(staff, "10000"), HttpStatusCode.BadRequest, "patients.invalid_search");
        AssertCode(await SearchAsync(staff, "Synthetic", limit: 51), HttpStatusCode.BadRequest, "patients.invalid_search");
        AssertCode(await SearchAsync(staff, "%"), HttpStatusCode.BadRequest, "patients.invalid_search");
        Assert.Empty(Names(await SearchAsync(staff, "%_")));

        // Keyset: a record inserted before the cursor during paging is neither repeated nor makes the walk skip.
        var first = await SearchAsync(staff, "synthetic", limit: 2);
        Assert.Equal(["Synthetic Alpha", "Synthetic Beta"], Names(first));
        await RegisterAsync(staff, "Synthetic Aardvark", Phone(5));
        var cursor = first.Body.RootElement.GetProperty("nextCursor").GetString();
        var second = await SearchAsync(staff, "synthetic", cursor: cursor, limit: 2);
        Assert.Equal(["Synthetic Delta"], Names(second));
        Assert.Equal(JsonValueKind.Null, second.Body.RootElement.GetProperty("nextCursor").ValueKind);

        // Phone (6+ digits, partial) and exact record number.
        Assert.Equal(["Synthetic Beta"], Names(await SearchAsync(staff, Phone(3)[^6..])));
        var number = (await RowsAsync($"SELECT record_number FROM patients.patients WHERE id = '{ahmed}'")).Single();
        var byNumber = await SearchAsync(staff, number.ToLowerInvariant());
        Assert.Equal("record_number", byNumber.Body.RootElement.GetProperty("matchedBy").GetString());
        Assert.Equal(["أحمد مُحَمَّد"], Names(byNumber));

        Assert.True(await ScalarAsync("SELECT count(*) FROM identity_access.access_audit WHERE detail = 'directory_search'") >= 6);
        Assert.Equal(0, await ScalarAsync(
            "SELECT count(*) FROM identity_access.access_audit a WHERE row_to_json(a)::text ~* '(synthetic|احمد|100003)'"));
    }

    [Fact]
    public async Task Search_is_rate_limited_per_staff_member()
    {
        await using var world = await ArrangeAsync(services => services.Configure<DirectoryOptions>(o => o.SearchesPerMinutePerStaff = 2));
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var other = await StaffAsync(world.Factory, "reception.two", ["receptionist"]);

        AssertCode(await SearchAsync(staff, "Synthetic"), HttpStatusCode.OK);
        AssertCode(await staff.GetAsync($"{Patients}/recent"), HttpStatusCode.OK);
        AssertCode(await SearchAsync(staff, "Synthetic"), (HttpStatusCode)429, "patients.search_rate_limited");
        AssertCode(await SearchAsync(other, "Synthetic"), HttpStatusCode.OK);
    }

    [Fact]
    public async Task Profile_shows_unknown_age_honestly_edits_need_the_version_and_every_change_appends_a_revision()
    {
        await using var world = await ArrangeAsync();
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var owner = await StaffAsync(world.Factory, "owner.only", ["owner"]);
        var id = IdOf(await RegisterAsync(staff, "Profile Synthetic", Phone(1)));
        var profile = $"{Patients}/{id}/profile";

        var unknown = await staff.GetAsync(profile);
        AssertCode(unknown, HttpStatusCode.OK);
        Assert.Equal("unknown", unknown.Body.RootElement.GetProperty("ageStatus").GetString());
        Assert.Equal(JsonValueKind.Null, unknown.Body.RootElement.GetProperty("patient").GetProperty("ageYears").ValueKind);
        AssertCode(await owner.GetAsync(profile), HttpStatusCode.Forbidden, "auth.forbidden");

        var url = $"{Patients}/{id}/demographics";
        AssertCode(await staff.SendAsync(HttpMethod.Put, url, new { dateOfBirth = "2000-01-06", dobPrecision = "estimated", expectedVersion = 9 }),
            HttpStatusCode.Conflict, "patients.version_mismatch");
        AssertCode(await staff.SendAsync(HttpMethod.Put, url, new { dateOfBirth = "2000-01-06", dobPrecision = "estimated", expectedVersion = 1 }),
            HttpStatusCode.NoContent);
        var known = (await staff.GetAsync(profile)).Body.RootElement;
        Assert.Equal(29, known.GetProperty("patient").GetProperty("ageYears").GetInt32()); // birthday is tomorrow in Cairo
        Assert.Equal("estimated", known.GetProperty("dobPrecision").GetString());
        AssertCode(await staff.SendAsync(HttpMethod.Put, url, new { dateOfBirth = "2000-01-05", dobPrecision = "exact", email = "p@example.invalid", expectedVersion = 2 }),
            HttpStatusCode.NoContent);
        Assert.Equal(30, (await staff.GetAsync(profile)).Body.RootElement.GetProperty("patient").GetProperty("ageYears").GetInt32());
        AssertCode(await staff.SendAsync(HttpMethod.Put, url, new { dateOfBirth = "2000-01-05", dobPrecision = "exact", email = "p@example.invalid", expectedVersion = 3 }),
            HttpStatusCode.Conflict, "patients.unchanged");

        var history = await staff.GetAsync($"{Patients}/{id}/revisions");
        AssertCode(history, HttpStatusCode.OK);
        Assert.Equal(["registered", "demographics", "demographics"],
            history.Body.RootElement.EnumerateArray().Select(r => r.GetProperty("action").GetString()));
        AssertCode(await owner.GetAsync($"{Patients}/{id}/revisions"), HttpStatusCode.Forbidden, "auth.forbidden");
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync("UPDATE patients.patient_revisions SET reason = 'rewritten'"));
        // No verification path exists: the database still refuses the status, and no route offers it.
        await AssertRejectedAsync("23514", "ck_patients_identity_status", () => ExecuteAsync("UPDATE patients.patients SET identity_status = 'verified'"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.identity_markers WHERE marker = 'first_formal_verification'"));
    }

    [Fact]
    public void Age_counts_birthdays_at_the_clinic_date_including_leap_days()
    {
        Assert.Equal(29, PatientAge.Years(new DateOnly(2000, 1, 6), new DateOnly(2030, 1, 5)));
        Assert.Equal(30, PatientAge.Years(new DateOnly(2000, 1, 5), new DateOnly(2030, 1, 5)));
        Assert.Equal(29, PatientAge.Years(new DateOnly(2000, 2, 29), new DateOnly(2030, 2, 27)));
        Assert.Equal(30, PatientAge.Years(new DateOnly(2000, 2, 29), new DateOnly(2030, 2, 28)));
        Assert.Equal(32, PatientAge.Years(new DateOnly(2000, 2, 29), new DateOnly(2032, 2, 29)));
        Assert.Equal(31, PatientAge.Years(new DateOnly(2000, 2, 29), new DateOnly(2032, 2, 28)));
        Assert.Equal(0, PatientAge.Years(new DateOnly(2030, 1, 5), new DateOnly(2030, 1, 5)));
    }

    [Fact]
    public async Task A_guardian_or_emergency_relationship_grants_no_booking_access_and_ends_without_losing_history()
    {
        await using var world = await ArrangeAsync();
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        // The adult books online with phone 1 (granted); the dependent is registered by staff and booked by staff.
        var adult = await PatientOfAsync(await BookedReferenceAsync(world, Phone(1), "Adult Synthetic", Slot(0)));
        var child = IdOf(await RegisterAsync(staff, "Child Synthetic", Phone(2)));
        var booked = await WriteAsync(staff, "/api/admin/appointments", new
        {
            patientName = "Child Synthetic", phone = Phone(2), doctorId = world.Doctor, serviceId = world.Service, startAtUtc = Slot(1), patientId = child,
        });
        AssertCode(booked, HttpStatusCode.Created);
        var childReference = booked.Body.RootElement.GetProperty("reference").GetString()!;
        var grants = await ScalarAsync("SELECT count(*) FROM patients.channel_grants");
        var url = $"{Patients}/{child}/relationships";

        AssertCode(await WriteAsync(staff, url, new { kind = "guardian", relatedPatientId = child, expectedVersion = 1 }),
            HttpStatusCode.Conflict, "patients.relationship_conflict");
        AssertCode(await WriteAsync(staff, url, new { kind = "guardian", relatedPatientId = adult, isPrimary = true, expectedVersion = 1 }), HttpStatusCode.NoContent);
        AssertCode(await WriteAsync(staff, url, new { kind = "guardian", relatedPatientId = adult, expectedVersion = 2 }),
            HttpStatusCode.Conflict, "patients.relationship_conflict");
        AssertCode(await WriteAsync(staff, url, new { kind = "emergency", relatedName = "Neighbour Synthetic", relatedPhone = Phone(9), isPrimary = true, expectedVersion = 2 }),
            HttpStatusCode.NoContent);
        AssertCode(await WriteAsync(staff, url, new { kind = "emergency", relatedName = "Aunt Synthetic", relatedPhone = Phone(8), isPrimary = true, expectedVersion = 3 }),
            HttpStatusCode.NoContent);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.patient_relationships WHERE kind = 'emergency' AND is_primary AND ended_at_utc IS NULL"));
        Assert.Equal(2, await ScalarAsync("SELECT count(*) FROM patients.patient_relationships WHERE kind = 'emergency' AND ended_at_utc IS NULL"));

        // No grant, and the guardian's verified phone cannot manage the dependent's booking.
        Assert.Equal(grants, await ScalarAsync("SELECT count(*) FROM patients.channel_grants"));
        var token = await ManagementTokenAsync(world, Phone(1), childReference);
        var (status, _) = await LookupAsync(world, childReference, token);
        Assert.NotEqual(HttpStatusCode.OK, status);

        var guardian = Guid.Parse((await RowsAsync("SELECT id::text FROM patients.patient_relationships WHERE kind = 'guardian'")).Single());
        AssertCode(await WriteAsync(staff, $"{url}/{guardian}/end", new { reason = "Synthetic: ended", expectedVersion = 4 }), HttpStatusCode.NoContent);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.patient_relationships WHERE kind = 'guardian' AND ended_at_utc IS NOT NULL"));
        var profile = (await staff.GetAsync($"{Patients}/{child}/profile")).Body.RootElement;
        Assert.Equal(3, profile.GetProperty("relationships").GetArrayLength()); // the ended one stays visible
        var inverse = (await staff.GetAsync($"{Patients}/{adult}/profile")).Body.RootElement.GetProperty("relatedToThisRecord");
        Assert.Equal(0, inverse.GetArrayLength());

        // A family may share one phone under the same label; the same name + phone is still a duplicate.
        AssertCode(await WriteAsync(staff, url, new { kind = "sibling", relatedName = "First Sibling Synthetic", relatedPhone = Phone(7), expectedVersion = 5 }),
            HttpStatusCode.NoContent);
        AssertCode(await WriteAsync(staff, url, new { kind = "sibling", relatedName = "Second Sibling Synthetic", relatedPhone = Phone(7), expectedVersion = 6 }),
            HttpStatusCode.NoContent);
        AssertCode(await WriteAsync(staff, url, new { kind = "sibling", relatedName = "Second Sibling Synthetic", relatedPhone = Phone(7), expectedVersion = 7 }),
            HttpStatusCode.Conflict, "patients.relationship_conflict");
    }

    [Fact]
    public async Task Removing_the_email_never_leaves_a_record_without_a_contact()
    {
        await using var world = await ArrangeAsync();
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var patient = IdOf(await RegisterAsync(staff, "Email Only Synthetic", email: "only@example.invalid"));

        AssertCode(await staff.SendAsync(HttpMethod.Put, $"{Patients}/{patient}/demographics", new { expectedVersion = 1 }),
            HttpStatusCode.Conflict, "patients.last_contact");
        AssertCode(await WriteAsync(staff, $"{Patients}/{patient}/contacts", new { phone = Phone(1), expectedVersion = 1 }), HttpStatusCode.NoContent);
        AssertCode(await staff.SendAsync(HttpMethod.Put, $"{Patients}/{patient}/demographics", new { expectedVersion = 2 }), HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Patient_summaries_are_batched_bounded_audited_and_tell_none_from_a_record_without_bookings()
    {
        await using var world = await ArrangeAsync();
        var booked = await PatientOfAsync(await BookedReferenceAsync(world, Phone(1), "Summary Booked Synthetic", Slot(0)));
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var owner = await StaffAsync(world.Factory, "owner.only", ["owner"]);
        var empty = IdOf(await RegisterAsync(reception, "Summary Empty Synthetic", Phone(2)));
        const string url = "/api/admin/appointments/patient-summaries";

        AssertCode(await WriteAsync(owner, url, new { patientIds = new[] { booked } }), HttpStatusCode.Forbidden, "auth.forbidden");
        AssertCode(await WriteAsync(reception, url, new { patientIds = Array.Empty<Guid>() }), HttpStatusCode.BadRequest, "booking.invalid_request");
        AssertCode(await WriteAsync(reception, url, new { patientIds = Enumerable.Range(0, 51).Select(_ => Guid.NewGuid()).ToArray() }),
            HttpStatusCode.BadRequest, "booking.invalid_request");

        var answer = await WriteAsync(reception, url, new { patientIds = new[] { booked, empty } });
        AssertCode(answer, HttpStatusCode.OK);
        var items = answer.Body.RootElement.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("patientId").GetGuid());
        Assert.Equal(1, items[booked].GetProperty("appointments").GetInt32());
        Assert.Equal(1, items[booked].GetProperty("upcoming").GetInt32());
        Assert.Equal(0, items[empty].GetProperty("appointments").GetInt32()); // a record without bookings answers 0, not missing
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit WHERE detail = 'patient_summaries'"));
    }

    [Fact]
    public async Task Archive_hides_from_default_search_keeps_bookings_and_grants_and_reactivates()
    {
        await using var world = await ArrangeAsync();
        var reference = await BookedReferenceAsync(world, Phone(1), "Archived Synthetic", Slot(0));
        var patient = await PatientOfAsync(reference);
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var admin = await StaffAsync(world.Factory, "admin.one", ["clinic_admin"]);
        var before = await RowsAsync("SELECT concat_ws('|', status, version) FROM booking.appointments");

        AssertCode(await WriteAsync(reception, $"{Patients}/{patient}/archive", new { reason = "Synthetic: moved away", expectedVersion = 1 }),
            HttpStatusCode.Forbidden, "auth.forbidden");
        AssertCode(await WriteAsync(admin, $"{Patients}/{patient}/archive", new { expectedVersion = 1 }), HttpStatusCode.BadRequest, "patients.invalid_request");
        AssertCode(await WriteAsync(admin, $"{Patients}/{patient}/archive", new { reason = "Synthetic: moved away", expectedVersion = 1 }), HttpStatusCode.NoContent);
        AssertCode(await WriteAsync(admin, $"{Patients}/{patient}/archive", new { reason = "again", expectedVersion = 2 }), HttpStatusCode.Conflict, "patients.already_archived");

        Assert.Equal(before, await RowsAsync("SELECT concat_ws('|', status, version) FROM booking.appointments"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.channel_grants WHERE revoked_at_utc IS NULL"));
        Assert.Empty(Names(await SearchAsync(admin, "Archived Synthetic")));
        Assert.Equal(["Archived Synthetic"], Names(await SearchAsync(admin, "Archived Synthetic", status: "archived")));
        // Self-service unchanged: the patient still manages the booking online.
        var (status, _) = await LookupAsync(world, reference, await ManagementTokenAsync(world, Phone(1), reference));
        Assert.Equal(HttpStatusCode.OK, status);

        AssertCode(await WriteAsync(admin, $"{Patients}/{patient}/reactivate", new { reason = "Synthetic: back", expectedVersion = 2 }), HttpStatusCode.NoContent);
        Assert.Equal(["Archived Synthetic"], Names(await SearchAsync(admin, "Archived Synthetic")));
        Assert.Equal(["archive", "reactivate"], await RowsAsync(
            $"SELECT detail FROM identity_access.access_audit WHERE resource_id = '{patient}' AND action = 'status_change' ORDER BY occurred_at_utc"));
        Assert.Equal(["archived", "reactivated"], await RowsAsync(
            $"SELECT action FROM patients.patient_revisions WHERE patient_id = '{patient}' ORDER BY version"));
    }
}
