using System.Net;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Patients.Admin;
using DentalClinic.Modules.Patients.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DentalClinic.Api.Tests.Identity;

/// <summary>AC-IDN-05 (EDHR-002B part), staff selection, subjects, audit redaction and atomicity (Issue #41).</summary>
public sealed class IdentityAdminTests(PostgresDatabaseFixture database) : IdentityTestBase(database)
{
    private static object StaffBody(World w, string start, string name, string phone, Guid? patientId = null, bool createNew = false,
        bool allow = false) => new
        {
            patientName = name,
            phone,
            doctorId = w.Doctor,
            serviceId = w.Service,
            startAtUtc = start,
            patientId,
            createNewPatient = createNew ? true : (bool?)null,
            acknowledgeDuplicate = createNew ? true : (bool?)null,
            allowPhoneSelfService = allow ? true : (bool?)null,
            grantReason = allow ? "Synthetic in-person consent" : null,
        };

    private async Task<(Guid Patient, string Reference)> SeedRecordAsync(World world, int slot = 0)
    {
        var reference = await BookedReferenceAsync(world, Phone(1), "Admin Synthetic", Slot(slot));
        return (await PatientOfAsync(reference), reference);
    }

    [Fact]
    public async Task Name_correction_is_versioned_evidenced_unaudited_in_content_and_irreversible()
    {
        await using var world = await ArrangeAsync();
        var (patient, _) = await SeedRecordAsync(world);
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var url = $"/api/admin/patients/{patient}/name-correction";

        AssertCode(await WriteAsync(staff, url, new { newName = "Corrected Synthetic", reason = "x", expectedVersion = 1 }),
            HttpStatusCode.BadRequest, "patients.invalid_request"); // not confirmed in person
        AssertCode(await WriteAsync(staff, url, new { newName = "Corrected Synthetic", reason = "x", expectedVersion = 9, confirmedInPerson = true }),
            HttpStatusCode.Conflict, "patients.version_mismatch");
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.identity_markers"));

        AssertCode(await WriteAsync(staff, url,
            new { newName = "Corrected Synthetic", reason = "Synthetic spelling", expectedVersion = 1, confirmedInPerson = true }), HttpStatusCode.NoContent);

        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.patients WHERE full_name = 'Corrected Synthetic' AND version = 2 AND identity_status = 'unverified'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.patient_name_revisions WHERE old_name = 'Admin Synthetic' AND new_name = 'Corrected Synthetic' AND version = 2"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.identity_markers WHERE marker = 'first_name_correction'"));
        Assert.Equal(0, await ScalarAsync(
            "SELECT count(*) FROM identity_access.access_audit a WHERE row_to_json(a)::text LIKE '%Synthetic%'"));
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync("UPDATE patients.patient_name_revisions SET reason = 'rewritten'"));
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync("DELETE FROM patients.patient_name_revisions"));
        // After the first correction the database refuses any rename without evidence (so an old build cannot rename).
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync("UPDATE patients.patients SET full_name = 'Silent Rename'"));

        var revisions = await staff.GetAsync($"/api/admin/patients/{patient}/name-revisions");
        AssertCode(revisions, HttpStatusCode.OK);
        using var owner = await StaffAsync(world.Factory, "owner.only", ["owner"]);
        AssertCode(await owner.GetAsync($"/api/admin/patients/{patient}/name-revisions"), HttpStatusCode.Forbidden, "auth.forbidden");
        AssertCode(await owner.GetAsync($"/api/admin/patients/{patient}"), HttpStatusCode.Forbidden, "auth.forbidden");
        AssertCode(await owner.GetAsync($"/api/admin/patients/{Guid.NewGuid()}"), HttpStatusCode.Forbidden, "auth.forbidden");

        // The owner-only audit viewer sees the rows but no patient identifier.
        var audit = await owner.GetAsync("/api/admin/audit/access?limit=100");
        AssertCode(audit, HttpStatusCode.OK);
        var patientRows = audit.Body.RootElement.GetProperty("items").EnumerateArray()
            .Where(i => i.GetProperty("resourceType").GetString()?.StartsWith("patient", StringComparison.Ordinal) == true).ToList();
        Assert.NotEmpty(patientRows);
        Assert.All(patientRows, i => Assert.Equal(System.Text.Json.JsonValueKind.Null, i.GetProperty("resourceId").ValueKind));
        Assert.DoesNotContain(patient.ToString(), audit.Body.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Lookup_returns_minimum_fields_with_unknown_age_and_is_audited_without_the_phone()
    {
        await using var world = await ArrangeAsync();
        var (patient, _) = await SeedRecordAsync(world);
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"], world.Doctor);

        var found = await WriteAsync(doctor, "/api/admin/patients/lookup", new { phone = Phone(1) });

        AssertCode(found, HttpStatusCode.OK);
        var record = found.Body.RootElement.GetProperty("items").EnumerateArray().Single().GetProperty("patient");
        Assert.Equal(["ageYears", "fullName", "id", "identityStatus", "recordNumber", "version"],
            record.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, record.GetProperty("ageYears").ValueKind);
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM identity_access.access_audit WHERE detail = 'phone_lookup' AND resource_id = '{patient}'"));
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM identity_access.access_audit a WHERE row_to_json(a)::text LIKE '%{Phone(1)}%'"));
        // Lookup permission does not grant booking.
        AssertCode(await WriteAsync(doctor, "/api/admin/appointments", StaffBody(world, Slot(3), "X Synthetic", Phone(1))),
            HttpStatusCode.Forbidden, "auth.forbidden");
    }

    [Fact]
    public async Task Staff_booking_keeps_the_old_shape_requires_selection_for_several_records_and_grants_only_explicitly()
    {
        await using var world = await ArrangeAsync();
        var (patient, _) = await SeedRecordAsync(world);
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        const string url = "/api/admin/appointments";

        var reused = await WriteAsync(staff, url, StaffBody(world, Slot(1), "Typed Synthetic", Phone(1)));
        AssertCode(reused, HttpStatusCode.Created);
        Assert.Equal("reused", reused.Body.RootElement.GetProperty("patientRegistration").GetString());
        Assert.True(reused.Body.RootElement.GetProperty("onlineSelfService").GetBoolean());

        AssertCode(await WriteAsync(staff, url, StaffBody(world, Slot(2), "New Synthetic", Phone(1), createNew: true)),
            HttpStatusCode.Conflict, "patients.phone_sharing_not_enabled");
        AssertCode(await WriteAsync(staff, url, StaffBody(world, Slot(2), "Selected Synthetic", Phone(2), patient)), HttpStatusCode.Created);
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM patients.channel_grants WHERE phone_e164 = '{Phone(2)}'"));

        var granted = await WriteAsync(staff, url, StaffBody(world, Slot(3), "Selected Synthetic", Phone(2), patient, allow: true));
        AssertCode(granted, HttpStatusCode.Created);
        Assert.True(granted.Body.RootElement.GetProperty("onlineSelfService").GetBoolean());
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.channel_grants WHERE phone_e164 = '{Phone(2)}' AND source = 'staff'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit WHERE detail = 'channel_grant'"));

        await ActivateSharingAsync();
        var second = await WriteAsync(staff, url, StaffBody(world, Slot(4), "Sibling Synthetic", Phone(1), createNew: true));
        AssertCode(second, HttpStatusCode.Created);
        Assert.False(second.Body.RootElement.GetProperty("onlineSelfService").GetBoolean()); // no implicit grant
        var ambiguous = await WriteAsync(staff, url, StaffBody(world, Slot(5), "Which Synthetic", Phone(1)));
        AssertCode(ambiguous, HttpStatusCode.Conflict, "patients.selection_required");
        Assert.DoesNotContain("Synthetic", ambiguous.Body.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Subjects_are_appended_only_while_open_need_a_reason_and_never_change_the_booking()
    {
        await using var world = await ArrangeAsync();
        var (patient, reference) = await SeedRecordAsync(world);
        await ActivateSharingAsync();
        await BookingTokenAsync(world, Phone(1), "Child Synthetic");
        var child = Guid.Parse((await RowsAsync("SELECT id::text FROM patients.patients WHERE full_name = 'Child Synthetic'")).Single());
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var detail = $"/api/admin/appointments/{reference}";
        var url = $"{detail}/subject";

        var before = (await staff.GetAsync(detail)).Body.RootElement.GetProperty("subject");
        Assert.Equal("unconfirmed", before.GetProperty("state").GetString());
        var history = await ScalarAsync("SELECT count(*) FROM booking.appointment_history");

        AssertCode(await WriteAsync(staff, url, new { subjectPatientId = child, expectedSequence = 0 }),
            HttpStatusCode.BadRequest, "booking.subject_reason_required");
        AssertCode(await WriteAsync(staff, url, new { subjectPatientId = child, reason = "Synthetic: visit is for the child", expectedSequence = 0 }),
            HttpStatusCode.NoContent);
        AssertCode(await WriteAsync(staff, url, new { subjectPatientId = patient, expectedSequence = 0 }),
            HttpStatusCode.Conflict, "booking.subject_changed");
        AssertCode(await WriteAsync(staff, url, new { subjectPatientId = patient, expectedSequence = 1 }), HttpStatusCode.NoContent);

        Assert.Equal(patient, await PatientOfAsync(reference));
        Assert.Equal(history, await ScalarAsync("SELECT count(*) FROM booking.appointment_history"));
        Assert.Equal(1, await ScalarAsync("SELECT version FROM booking.appointments"));
        await AssertRejectedAsync("23001", null!, () => ExecuteAsync("UPDATE booking.appointment_subjects SET reason = 'rewritten'"));

        AssertCode(await StatusAsync(staff, reference, "checked_in", 1), HttpStatusCode.OK);
        AssertCode(await StatusAsync(staff, reference, "in_progress", 2), HttpStatusCode.OK);
        AssertCode(await WriteAsync(staff, url, new { subjectPatientId = child, reason = "late", expectedSequence = 2 }),
            HttpStatusCode.Conflict, "booking.subject_not_assignable");
        await AssertRejectedAsync("23514", "ck_appointment_subjects_status", () => ExecuteAsync(
            $"INSERT INTO booking.appointment_subjects SELECT id, 3, '{child}', 'x', gen_random_uuid(), now() FROM booking.appointments"));
    }

    [Fact]
    public async Task An_audit_failure_or_a_failure_before_commit_leaves_no_identity_change()
    {
        await using var world = await ArrangeAsync(services =>
            services.Replace(ServiceDescriptor.Singleton<IPatientCommandObserver>(new FailingCommand())));
        var (patient, _) = await SeedRecordAsync(world);
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);

        var failed = await WriteAsync(staff, $"/api/admin/patients/{patient}/name-correction",
            new { newName = "Never Saved", reason = "x", expectedVersion = 1, confirmedInPerson = true });
        AssertCode(failed, HttpStatusCode.InternalServerError);
        AssertCode(await RevokeAsync(staff, patient, Phone(1)), HttpStatusCode.InternalServerError);

        await ExecuteAsync("ALTER TABLE identity_access.access_audit ADD CONSTRAINT ck_test_refuse CHECK (false) NOT VALID");
        try
        {
            AssertCode(await RevokeAsync(staff, patient, Phone(1)), HttpStatusCode.ServiceUnavailable, "audit.unavailable");
            AssertCode(await staff.GetAsync($"/api/admin/patients/{patient}"), HttpStatusCode.ServiceUnavailable, "audit.unavailable");
        }
        finally
        {
            await ExecuteAsync("ALTER TABLE identity_access.access_audit DROP CONSTRAINT ck_test_refuse");
        }

        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.identity_markers"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.patient_name_revisions"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.channel_grants WHERE revoked_at_utc IS NULL"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.patients WHERE version = 1 AND full_name = 'Admin Synthetic'"));
    }

    [Fact]
    public async Task Two_concurrent_phone_changes_to_one_number_leave_one_active_grant()
    {
        await using var world = await ArrangeAsync();
        var (first, _) = await SeedRecordAsync(world);
        var second = await PatientOfAsync(await BookedReferenceAsync(world, Phone(2), "Second Synthetic", Slot(1)));
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var other = await StaffAsync(world.Factory, "reception.two", ["receptionist"]);

        var results = await Task.WhenAll(ChangePhoneAsync(staff, first, Phone(1), Phone(3)), ChangePhoneAsync(other, second, Phone(2), Phone(3)));

        Assert.Single(results, r => r.Status == HttpStatusCode.NoContent);
        Assert.Single(results, r => r.Code == "patients.phone_sharing_not_enabled");
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.channel_grants WHERE phone_e164 = '{Phone(3)}' AND revoked_at_utc IS NULL"));
    }

    [Fact]
    public async Task A_revoked_role_or_session_cannot_change_a_record()
    {
        await using var world = await ArrangeAsync();
        var (patient, _) = await SeedRecordAsync(world);
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        await ApplyAsync(world.Factory, "reception.one", "revoke-role", "--role", "receptionist");

        var response = await RevokeAsync(staff, patient, Phone(1));

        Assert.True(response.Status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.channel_grants WHERE revoked_at_utc IS NULL"));
    }

    [Fact]
    public async Task Phone_sharing_activation_is_refused_by_this_release_even_for_an_owner()
    {
        await using var world = await ArrangeAsync();
        await AccountAsync(world.Factory, "owner.only", ["owner"]);
        var owner = Guid.Parse((await RowsAsync("SELECT id::text FROM identity_access.staff_accounts WHERE username = 'owner.only'")).Single());
        await using var scope = world.Factory.Services.CreateAsyncScope();
        var activation = scope.ServiceProvider.GetRequiredService<PhoneSharingActivation>();
        var preview = await activation.PreviewAsync(Ct);

        Assert.False(preview.Available);
        Assert.Equal(ActivationResult.UnavailableInThisRelease, await activation.ApplyAsync(owner, preview.Fingerprint, Ct));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.identity_markers"));
    }

    [Fact]
    public async Task With_a_synthetic_open_gate_activation_is_previewed_confirmed_audited_and_one_way()
    {
        await using var world = await ArrangeAsync(services =>
            services.Replace(ServiceDescriptor.Singleton<IPhoneSharingActivationGate>(new OpenGate())));
        await AccountAsync(world.Factory, "owner.only", ["owner"]);
        var owner = Guid.Parse((await RowsAsync("SELECT id::text FROM identity_access.staff_accounts WHERE username = 'owner.only'")).Single());
        await using var scope = world.Factory.Services.CreateAsyncScope();
        var activation = scope.ServiceProvider.GetRequiredService<PhoneSharingActivation>();
        var preview = await activation.PreviewAsync(Ct);

        Assert.Equal(ActivationResult.PlanChanged, await activation.ApplyAsync(owner, "0000000000000000", Ct));
        Assert.Equal(ActivationResult.Activated, await activation.ApplyAsync(owner, preview.Fingerprint, Ct));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit WHERE detail = 'phone_sharing_activation'"));
        await using var second = world.Factory.Services.CreateAsyncScope();
        var again = second.ServiceProvider.GetRequiredService<PhoneSharingActivation>();
        Assert.Equal(ActivationResult.AlreadyActive, await again.ApplyAsync(owner, preview.Fingerprint, Ct));
    }

    private sealed class FailingCommand : IPatientCommandObserver
    {
        public Task BeforeCommitAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("forced failure");
    }

    private sealed class OpenGate : IPhoneSharingActivationGate
    {
        public bool IsOpen => true;
    }
}
