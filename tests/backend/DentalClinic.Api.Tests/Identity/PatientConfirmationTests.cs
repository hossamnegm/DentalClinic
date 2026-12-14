using System.Net;
using System.Text.Json;
using DentalClinic.Api.Tests.Admin;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Patients.Admin;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DentalClinic.Api.Tests.Identity;

/// <summary>
/// EDHR-002C-V V-1 in-person patient confirmation (DEC-034, Issue #49) on real PostgreSQL, synthetic data only. The gate is
/// opened only by inserting its marker into the throwaway <c>dc_test_</c> database.
/// </summary>
public abstract class ConfirmationTestBase(PostgresDatabaseFixture database) : IdentityTestBase(database)
{
    protected const string Patients = "/api/admin/patients";
    protected const string Name = "Synthetic Confirmed";
    protected const string Dob = "1990-04-02";

    protected Task GateAsync() => ExecuteAsync(
        "INSERT INTO patients.identity_markers (marker, recorded_at_utc, recorded_by_staff_id) VALUES ('patient_confirmation_enabled', now(), gen_random_uuid())");

    protected static async Task<Guid> RecordAsync(
        AdminBrowser staff, int phone, string name = Name, string? dob = Dob, string? precision = "exact", string? sex = "female")
    {
        object Body(Guid[]? acknowledged) => new
        {
            fullName = name,
            phone = Phone(phone),
            dateOfBirth = dob,
            dobPrecision = dob is null ? null : precision,
            sex,
            acknowledgedCandidateIds = acknowledged,
        };
        var response = await WriteAsync(staff, Patients, Body(null));
        if (response.Code == "patients.duplicate_candidates")
        {
            // Distinct synthetic people that only look alike: the registrar acknowledges the candidates.
            var candidates = response.Body.RootElement.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("id").GetGuid()).ToArray();
            response = await WriteAsync(staff, Patients, Body(candidates));
        }

        Assert.True(response.Status is HttpStatusCode.Created or HttpStatusCode.OK, $"registration failed: {response.Body.RootElement}");
        return response.Body.RootElement.GetProperty("patientId").GetGuid();
    }

    protected static object Confirmed(int version, string name = Name, string dob = Dob, string sex = "female", string? note = null) => new
    {
        expectedVersion = version,
        method = "in_person_patient_confirmation",
        inPersonConfirmed = true,
        fullName = name,
        dateOfBirth = dob,
        dobPrecision = "exact",
        sex,
        note,
    };

    protected static Task<AdminResponse> ConfirmAsync(AdminBrowser staff, Guid patient, object body, string? key = null) =>
        WriteAsync(staff, $"{Patients}/{patient}/identity-verification", body, key);

    protected static Task<AdminResponse> CorrectAsync(AdminBrowser staff, Guid patient, int version, string dob, string name = Name, string sex = "female") =>
        WriteAsync(staff, $"{Patients}/{patient}/identity-verification/correction", new
        {
            expectedVersion = version,
            method = "in_person_patient_confirmation",
            inPersonConfirmed = true,
            fullName = name,
            dateOfBirth = dob,
            dobPrecision = "exact",
            sex,
            reason = "Synthetic: patient restated the date",
        });

    protected static Task<AdminResponse> RevokeConfirmationAsync(AdminBrowser staff, Guid patient, int version) =>
        WriteAsync(staff, $"{Patients}/{patient}/identity-verification/revocation", new { expectedVersion = version, reason = "Synthetic: entered on the wrong record" });

    protected static Task<AdminResponse> RejectAsync(
        AdminBrowser staff, Guid patient, int version, string reasonCode = "details_mismatch", string? note = null, string? key = null) =>
        WriteAsync(staff, $"{Patients}/{patient}/identity-verification/rejection", new { expectedVersion = version, reasonCode, note }, key);

    protected static Task<AdminResponse> ResolveCaseAsync(AdminBrowser staff, Guid caseId, int version) =>
        WriteAsync(staff, $"{Patients}/review-cases/{caseId}/resolution", new { resolution = "reviewed", reason = "Synthetic: same person", expectedVersion = version });

    protected static Task<AdminResponse> DemographicsAsync(
        AdminBrowser staff, Guid patient, int version, string? dob = Dob, string? precision = "exact", string? sex = null, string? email = null, bool? clearSex = null) =>
        staff.SendAsync(HttpMethod.Put, $"{Patients}/{patient}/demographics", new
        {
            dateOfBirth = dob,
            dobPrecision = dob is null ? null : precision,
            email,
            reason = "Synthetic: patient restated",
            expectedVersion = version,
            sex,
            clearSex,
        });

    protected Task<long> EventsAsync(Guid patient) =>
        ScalarAsync($"SELECT count(*) FROM patients.patient_identity_verifications WHERE patient_id = '{patient}'");

    protected async Task<string> StatusOfAsync(Guid patient) =>
        (await RowsAsync($"SELECT identity_status FROM patients.patients WHERE id = '{patient}'")).Single();
}

/// <summary>AC-VER-01…06, 08…10, 15 at the API.</summary>
public sealed class PatientConfirmationTests(PostgresDatabaseFixture database) : ConfirmationTestBase(database)
{
    [Fact]
    public async Task AC_VER_02_the_gate_is_off_by_default_and_refuses_every_command()
    {
        await using var world = await ArrangeAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        var patient = await RecordAsync(doctor, 1);

        var profile = await doctor.SendAsync(HttpMethod.Get, $"{Patients}/{patient}/profile");
        Assert.False(profile.Body.RootElement.GetProperty("patientConfirmationEnabled").GetBoolean());
        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(1)), HttpStatusCode.Conflict, "patients.verification_disabled");
        AssertCode(await RejectAsync(doctor, patient, 1), HttpStatusCode.Conflict, "patients.verification_disabled");
        AssertCode(await RevokeConfirmationAsync(doctor, patient, 1), HttpStatusCode.Conflict, "patients.verification_disabled");
        AssertCode(await CorrectAsync(doctor, patient, 1, "1990-04-03"), HttpStatusCode.Conflict, "patients.verification_disabled");

        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(
            $"INSERT INTO patients.patient_identity_verifications (id, patient_id, patient_version, action, method, in_person_confirmed, full_name, date_of_birth, dob_precision, sex, actor_staff_id, idempotency_key, request_fingerprint, created_at_utc) VALUES (gen_random_uuid(), '{patient}', 2, 'verified', 'in_person_patient_confirmation', true, '{Name}', '{Dob}', 'exact', 'female', gen_random_uuid(), 'k-12345678', 'f', now())"));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(
            $"UPDATE patients.patients SET identity_status = 'verified' WHERE id = '{patient}'"));
        Assert.Equal(0, await EventsAsync(patient));
        Assert.Equal("unverified", await StatusOfAsync(patient));
        Assert.Equal(1, await VersionOfAsync(patient));

        // The marker guard accepts the gate only in a test or synthetic database.
        Assert.Equal(1, await ScalarAsync(
            "SELECT count(*) FROM pg_proc WHERE proname = 'identity_markers_guard' AND prosrc LIKE '%dc_(test|synthetic)_%'"));
        await GateAsync();
        profile = await doctor.SendAsync(HttpMethod.Get, $"{Patients}/{patient}/profile");
        Assert.True(profile.Body.RootElement.GetProperty("patientConfirmationEnabled").GetBoolean());
    }

    [Fact]
    public async Task AC_VER_01_doctor_and_clinic_admin_confirm_unverified_and_provisional_records_without_documents()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        using var admin = await StaffAsync(world.Factory, "admin.one", ["clinic_admin"]);
        var unverified = await RecordAsync(admin, 1);
        await BookedReferenceAsync(world, Phone(2), "Holder Synthetic", Slot(0));
        await ActivateSharingAsync();
        var provisional = await PatientOfAsync(await BookedReferenceAsync(world, Phone(2), "Synthetic Provisional", Slot(1)));
        Assert.Equal("provisional", await StatusOfAsync(provisional));
        var version = await VersionOfAsync(provisional);
        AssertCode(await DemographicsAsync(admin, provisional, version, sex: "male"), HttpStatusCode.NoContent);
        Assert.Equal("provisional", await StatusOfAsync(provisional));

        var first = await ConfirmAsync(doctor, unverified, Confirmed(1));
        AssertCode(first, HttpStatusCode.OK);
        Assert.Equal(2, first.Body.RootElement.GetProperty("version").GetInt32());
        Assert.Equal("verified", first.Body.RootElement.GetProperty("identityStatus").GetString());
        AssertCode(await ConfirmAsync(admin, provisional, Confirmed(version + 1, "Synthetic Provisional", sex: "male")), HttpStatusCode.OK);

        foreach (var (patient, at) in new[] { (unverified, 2), (provisional, version + 2) })
        {
            Assert.Equal("verified", await StatusOfAsync(patient));
            Assert.Equal(at, await VersionOfAsync(patient));
            Assert.Equal(1, await ScalarAsync(
                $"SELECT count(*) FROM patients.patients p JOIN patients.patient_identity_verifications v ON v.id = p.current_verification_id WHERE p.id = '{patient}' AND v.action = 'verified' AND v.method = 'in_person_patient_confirmation' AND v.in_person_confirmed AND v.patient_version = {at}"));
            Assert.Equal(1, await ScalarAsync(
                $"SELECT count(*) FROM patients.patient_revisions WHERE patient_id = '{patient}' AND action = 'identity_verified' AND version = {at}"));
        }

        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.identity_markers WHERE marker = 'first_formal_verification'"));
        Assert.Equal(2, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit WHERE detail = 'identity_confirm' AND outcome = 'allowed'"));
        Assert.Equal(0, await ScalarAsync(
            $"SELECT count(*) FROM identity_access.access_audit a WHERE a::text ILIKE '%Synthetic%' OR a::text LIKE '%{Dob}%' OR a::text ILIKE '%female%'"));
        Assert.Equal(0, await ScalarAsync(
            "SELECT count(*) FROM information_schema.columns WHERE table_schema = 'patients' AND (column_name ILIKE '%document%' OR column_name ILIKE '%national%' OR column_name ILIKE '%passport%')"));

        // A confirmation of an already confirmed record is refused.
        AssertCode(await ConfirmAsync(doctor, unverified, Confirmed(2)), HttpStatusCode.Conflict, "patients.identity_already_verified");
    }

    [Fact]
    public async Task AC_VER_03_only_doctor_and_clinic_admin_attest_and_receptionists_cannot_change_a_confirmed_name()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        using var owner = await StaffAsync(world.Factory, "owner.one", ["owner"]);
        var patient = await RecordAsync(reception, 1);
        var other = await RecordAsync(reception, 2, "Synthetic Other");

        foreach (var staff in new[] { reception, owner })
        {
            AssertCode(await ConfirmAsync(staff, patient, Confirmed(1)), HttpStatusCode.Forbidden);
            AssertCode(await RejectAsync(staff, patient, 1), HttpStatusCode.Forbidden);
            AssertCode(await RevokeConfirmationAsync(staff, patient, 1), HttpStatusCode.Forbidden);
            AssertCode(await CorrectAsync(staff, patient, 1, "1990-04-03"), HttpStatusCode.Forbidden);
        }

        Assert.Equal(0, await EventsAsync(patient));
        Assert.Equal(1, await VersionOfAsync(patient));
        Assert.True(await ScalarAsync("SELECT count(*) FROM identity_access.access_audit WHERE outcome = 'denied'") >= 8);

        // History needs patients.write: a receptionist may read it, the owner may not.
        AssertCode(await reception.SendAsync(HttpMethod.Get, $"{Patients}/{patient}/identity-verifications"), HttpStatusCode.OK);
        AssertCode(await owner.SendAsync(HttpMethod.Get, $"{Patients}/{patient}/identity-verifications"), HttpStatusCode.Forbidden);

        // On an unconfirmed record the 002B name correction still works for a receptionist.
        AssertCode(await WriteAsync(reception, $"{Patients}/{other}/name-correction",
            new { newName = "Synthetic Other Fixed", reason = "Synthetic typo", expectedVersion = 1, confirmedInPerson = true }), HttpStatusCode.NoContent);

        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(1)), HttpStatusCode.OK);
        AssertCode(await WriteAsync(reception, $"{Patients}/{patient}/name-correction",
            new { newName = "Synthetic Renamed", reason = "Synthetic typo", expectedVersion = 2, confirmedInPerson = true }),
            HttpStatusCode.Forbidden, "patients.identity_attest_required");
        AssertCode(await WriteAsync(reception, $"{Patients}/{patient}/quarantine", new { reason = "Synthetic doubt", expectedVersion = 2 }),
            HttpStatusCode.Forbidden, "patients.identity_attest_required");
        Assert.Equal(2, await VersionOfAsync(patient));
        Assert.Equal(1, await EventsAsync(patient));

        // A doctor's name correction of a confirmed record appends a corrected event with the new name.
        AssertCode(await WriteAsync(doctor, $"{Patients}/{patient}/name-correction",
            new { newName = "Synthetic Renamed", reason = "Synthetic typo", expectedVersion = 2, confirmedInPerson = true }), HttpStatusCode.NoContent);
        Assert.Equal("verified", await StatusOfAsync(patient));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.patients p JOIN patients.patient_identity_verifications v ON v.id = p.current_verification_id WHERE p.id = '{patient}' AND v.action = 'corrected' AND v.full_name = 'Synthetic Renamed' AND p.full_name = 'Synthetic Renamed'"));
    }

    [Fact]
    public async Task AC_VER_04_and_06_incomplete_changed_stale_or_document_bearing_requests_write_nothing()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        var noSex = await RecordAsync(doctor, 1, sex: null, precision: "estimated");
        var noDob = await RecordAsync(doctor, 2, dob: null);
        var complete = await RecordAsync(doctor, 3);

        var incomplete = await ConfirmAsync(doctor, noSex, Confirmed(1));
        AssertCode(incomplete, HttpStatusCode.UnprocessableEntity, "patients.identity_fields_incomplete");
        Assert.Equal(["dobPrecision", "sex"], Strings(incomplete.Body.RootElement, "missingFields"));
        incomplete = await ConfirmAsync(doctor, noDob, Confirmed(1));
        AssertCode(incomplete, HttpStatusCode.UnprocessableEntity, "patients.identity_fields_incomplete");
        Assert.Equal(["dateOfBirth"], Strings(incomplete.Body.RootElement, "missingFields"));

        var bodies = new object[]
        {
            new { expectedVersion = 1, method = "in_person_patient_confirmation", inPersonConfirmed = false, fullName = Name, dateOfBirth = Dob, dobPrecision = "exact", sex = "female" },
            new { expectedVersion = 1, method = "document_check", inPersonConfirmed = true, fullName = Name, dateOfBirth = Dob, dobPrecision = "exact", sex = "female" },
            new { expectedVersion = 1, method = "in_person_patient_confirmation", inPersonConfirmed = true, fullName = Name, dateOfBirth = Dob, dobPrecision = "estimated", sex = "female" },
            new { expectedVersion = 1, method = "in_person_patient_confirmation", inPersonConfirmed = true, fullName = Name, dateOfBirth = Dob, dobPrecision = "exact", sex = "unspecified" },
            new { expectedVersion = 1, method = "in_person_patient_confirmation", inPersonConfirmed = true, fullName = Name, dateOfBirth = Dob, dobPrecision = "exact", sex = "female", documentType = "national_id" },
            new { expectedVersion = 1, method = "in_person_patient_confirmation", inPersonConfirmed = true, fullName = Name, dateOfBirth = Dob, dobPrecision = "exact", sex = "female", nationalIdNumber = "00000000000000" },
            new { expectedVersion = 1, method = "in_person_patient_confirmation", inPersonConfirmed = true, fullName = Name, dateOfBirth = "2031-01-01", dobPrecision = "exact", sex = "female" },
        };
        foreach (var body in bodies)
        {
            AssertCode(await ConfirmAsync(doctor, complete, body), HttpStatusCode.BadRequest);
        }

        AssertCode(await doctor.SendAsync(HttpMethod.Post, $"{Patients}/{complete}/identity-verification", Confirmed(1)), HttpStatusCode.BadRequest);
        AssertCode(await ConfirmAsync(doctor, complete, Confirmed(1, name: "Synthetic Somebody Else")), HttpStatusCode.Conflict, "patients.identity_values_changed");
        AssertCode(await ConfirmAsync(doctor, complete, Confirmed(1, dob: "1990-04-03")), HttpStatusCode.Conflict, "patients.identity_values_changed");
        AssertCode(await ConfirmAsync(doctor, complete, Confirmed(1, sex: "male")), HttpStatusCode.Conflict, "patients.identity_values_changed");
        AssertCode(await ConfirmAsync(doctor, complete, Confirmed(7)), HttpStatusCode.Conflict, "patients.version_mismatch");
        AssertCode(await ConfirmAsync(doctor, Guid.NewGuid(), Confirmed(1)), HttpStatusCode.NotFound, "patients.not_found");
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.patient_identity_verifications"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.patients WHERE version <> 1 OR identity_status <> 'unverified'"));

        // An estimated DOB becomes exact only through an explicit demographics edit; then the confirmation succeeds.
        AssertCode(await DemographicsAsync(doctor, noSex, 1, sex: "female"), HttpStatusCode.NoContent);
        Assert.Equal("unverified", await StatusOfAsync(noSex));
        AssertCode(await ConfirmAsync(doctor, noSex, Confirmed(2)), HttpStatusCode.OK);
    }

    [Fact]
    public async Task AC_VER_05_sex_is_optional_before_confirmation_and_only_male_or_female()
    {
        await using var world = await ArrangeAsync();
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var patient = await RecordAsync(reception, 1, sex: null, dob: null);
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM patients.patients WHERE id = '{patient}' AND sex IS NOT NULL"));
        foreach (var bad in new[] { "unspecified", "", "Male", "other" })
        {
            AssertCode(await WriteAsync(reception, Patients, new { fullName = "Synthetic Bad Sex", phone = Phone(9), sex = bad }), HttpStatusCode.BadRequest);
            AssertCode(await DemographicsAsync(reception, patient, 1, dob: null, sex: bad), HttpStatusCode.BadRequest);
        }

        AssertCode(await DemographicsAsync(reception, patient, 1, dob: null, sex: "male", clearSex: true), HttpStatusCode.BadRequest);
        AssertCode(await DemographicsAsync(reception, patient, 1, dob: "1990-04-02", precision: "estimated", sex: "male"), HttpStatusCode.NoContent);
        AssertCode(await DemographicsAsync(reception, patient, 2, dob: "1990-04-02", precision: "estimated"), HttpStatusCode.Conflict, "patients.unchanged");
        AssertCode(await DemographicsAsync(reception, patient, 2, dob: "1990-04-02", precision: "estimated", clearSex: true), HttpStatusCode.NoContent);
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM patients.patients WHERE id = '{patient}' AND sex IS NOT NULL"));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(
            $"UPDATE patients.patients SET sex = 'unspecified' WHERE id = '{patient}'"));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.patient_revisions WHERE patient_id = '{patient}' AND version = 2 AND snapshot ->> 'sex' = 'male'"));
    }

    [Fact]
    public async Task AC_VER_08_and_09_confirmed_fields_are_locked_corrections_append_and_revocation_keeps_every_event()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var patient = await RecordAsync(doctor, 1);
        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(1)), HttpStatusCode.OK);
        var first = (await RowsAsync($"SELECT v::text FROM patients.patient_identity_verifications v WHERE patient_id = '{patient}'")).Single();

        AssertCode(await DemographicsAsync(reception, patient, 2, dob: "1990-04-03"), HttpStatusCode.Conflict, "patients.identity_field_locked");
        AssertCode(await DemographicsAsync(reception, patient, 2, precision: "estimated"), HttpStatusCode.Conflict, "patients.identity_field_locked");
        AssertCode(await DemographicsAsync(reception, patient, 2, sex: "male"), HttpStatusCode.Conflict, "patients.identity_field_locked");
        AssertCode(await DemographicsAsync(reception, patient, 2, clearSex: true), HttpStatusCode.Conflict, "patients.identity_field_locked");
        AssertCode(await DemographicsAsync(reception, patient, 2, dob: null), HttpStatusCode.Conflict, "patients.identity_field_locked");
        // Contact details stay editable and do not touch the confirmation.
        AssertCode(await DemographicsAsync(reception, patient, 2, email: "synthetic.confirmed@example.test"), HttpStatusCode.NoContent);
        Assert.Equal("verified", await StatusOfAsync(patient));

        AssertCode(await CorrectAsync(doctor, patient, 3, Dob), HttpStatusCode.Conflict, "patients.unchanged");
        AssertCode(await CorrectAsync(doctor, patient, 3, "1990-04-03"), HttpStatusCode.OK);
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.patients p JOIN patients.patient_identity_verifications v ON v.id = p.current_verification_id WHERE p.id = '{patient}' AND v.action = 'corrected' AND p.date_of_birth = '1990-04-03' AND p.version = 4"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.patient_revisions WHERE patient_id = '{patient}' AND action = 'identity_corrected' AND version = 4"));

        AssertCode(await WriteAsync(doctor, $"{Patients}/{patient}/identity-verification/revocation", new { expectedVersion = 4 }), HttpStatusCode.BadRequest);
        AssertCode(await RevokeConfirmationAsync(doctor, patient, 4), HttpStatusCode.OK);
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.patients WHERE id = '{patient}' AND identity_status = 'unverified' AND current_verification_id IS NULL AND version = 5"));
        AssertCode(await RevokeConfirmationAsync(doctor, patient, 5), HttpStatusCode.Conflict, "patients.identity_not_verified");
        AssertCode(await CorrectAsync(doctor, patient, 5, "1990-04-04"), HttpStatusCode.Conflict, "patients.identity_not_verified");
        Assert.Equal(["verified", "corrected", "revoked"],
            await RowsAsync($"SELECT action FROM patients.patient_identity_verifications WHERE patient_id = '{patient}' ORDER BY patient_version"));
        Assert.Equal(first, (await RowsAsync($"SELECT v::text FROM patients.patient_identity_verifications v WHERE patient_id = '{patient}' AND action = 'verified'")).Single());

        // After revocation the record is editable again and can be confirmed afresh.
        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(5, dob: "1990-04-03")), HttpStatusCode.OK);
    }

    [Fact]
    public async Task AC_VER_09_quarantine_of_a_confirmed_record_revokes_it_and_quarantine_is_never_lifted()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        var patient = await RecordAsync(doctor, 1);
        var unconfirmed = await RecordAsync(doctor, 2, "Synthetic Unconfirmed");
        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(1)), HttpStatusCode.OK);

        AssertCode(await WriteAsync(doctor, $"{Patients}/{patient}/quarantine", new { reason = "Synthetic doubt", expectedVersion = 2 }), HttpStatusCode.NoContent);
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.patients WHERE id = '{patient}' AND identity_status = 'quarantined' AND current_verification_id IS NULL AND version = 3"));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.patient_identity_verifications WHERE patient_id = '{patient}' AND action = 'revoked' AND reason_code = 'quarantined' AND patient_version = 3"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.review_cases WHERE patient_id = '{patient}' AND kind = 'quarantine'"));

        AssertCode(await WriteAsync(doctor, $"{Patients}/{unconfirmed}/quarantine", new { reason = "Synthetic doubt", expectedVersion = 1 }), HttpStatusCode.NoContent);
        foreach (var (record, version) in new[] { (patient, 3), (unconfirmed, 2) })
        {
            AssertCode(await ConfirmAsync(doctor, record, Confirmed(version, record == patient ? Name : "Synthetic Unconfirmed")),
                HttpStatusCode.Conflict, "patients.record_quarantined");
            AssertCode(await RejectAsync(doctor, record, version), HttpStatusCode.Conflict, "patients.record_quarantined");
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(
                $"UPDATE patients.patients SET identity_status = 'unverified' WHERE id = '{record}'"));
            Assert.Equal("quarantined", await StatusOfAsync(record));
        }
    }

    [Fact]
    public async Task AC_VER_10_a_rejection_opens_one_mismatch_case_and_blocks_confirmation_until_resolved()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        var patient = await RecordAsync(doctor, 1);

        AssertCode(await RejectAsync(doctor, patient, 1, "other"), HttpStatusCode.BadRequest);
        AssertCode(await RejectAsync(doctor, patient, 1, "made_up"), HttpStatusCode.BadRequest);
        var first = await RejectAsync(doctor, patient, 1, note: "Synthetic: stated another birth date");
        AssertCode(first, HttpStatusCode.OK);
        var caseId = first.Body.RootElement.GetProperty("reviewCaseId").GetGuid();
        Assert.Equal("unverified", first.Body.RootElement.GetProperty("identityStatus").GetString());
        var second = await RejectAsync(doctor, patient, 2, "different_person");
        AssertCode(second, HttpStatusCode.OK);
        Assert.Equal(caseId, second.Body.RootElement.GetProperty("reviewCaseId").GetGuid());
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.review_cases WHERE patient_id = '{patient}' AND kind = 'verification_mismatch' AND occurrences = 2 AND id = '{caseId}'"));
        Assert.Equal(2, await ScalarAsync($"SELECT count(*) FROM patients.patient_revisions WHERE patient_id = '{patient}' AND action = 'identity_rejected'"));
        Assert.Equal("unverified", await StatusOfAsync(patient));
        Assert.Equal(0, await ScalarAsync(
            "SELECT count(*) FROM identity_access.access_audit a WHERE a::text ILIKE '%birth date%' OR a::text ILIKE '%different_person%'"));

        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(3)), HttpStatusCode.Conflict, "patients.identity_mismatch_open");
        AssertCode(await WriteAsync(doctor, $"{Patients}/review-cases/{caseId}/resolution", new { resolution = "reviewed", reason = "Synthetic: same person", expectedVersion = 2 }),
            HttpStatusCode.NoContent);
        Assert.Equal("unverified", await StatusOfAsync(patient));
        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(3)), HttpStatusCode.OK);
        AssertCode(await RejectAsync(doctor, patient, 4), HttpStatusCode.Conflict, "patients.identity_already_verified");
    }

    [Fact]
    public async Task AC_VER_15_a_replay_returns_the_same_result_and_a_changed_body_conflicts()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        using var admin = await StaffAsync(world.Factory, "admin.one", ["clinic_admin"]);
        var patient = await RecordAsync(doctor, 1);
        const string key = "confirm-synthetic-0001";

        var first = await ConfirmAsync(doctor, patient, Confirmed(1), key);
        AssertCode(first, HttpStatusCode.OK);
        var replay = await ConfirmAsync(doctor, patient, Confirmed(1), key);
        AssertCode(replay, HttpStatusCode.OK);
        Assert.True(replay.Body.RootElement.GetProperty("replayed").GetBoolean());
        Assert.Equal(first.Body.RootElement.GetProperty("eventId").GetGuid(), replay.Body.RootElement.GetProperty("eventId").GetGuid());
        Assert.Equal(2, replay.Body.RootElement.GetProperty("version").GetInt32());
        Assert.Equal("verified", replay.Body.RootElement.GetProperty("identityStatus").GetString());
        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(1, note: "Synthetic other note"), key), HttpStatusCode.Conflict, "patients.idempotency_conflict");
        AssertCode(await RevokeConfirmationAsync(doctor, patient, 2), HttpStatusCode.OK);
        // Still a replay after later changes; another actor's equal key is a different request.
        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(1), key), HttpStatusCode.OK);
        AssertCode(await ConfirmAsync(admin, patient, Confirmed(1), key), HttpStatusCode.Conflict, "patients.version_mismatch");
        Assert.Equal(2, await EventsAsync(patient));
    }

    [Fact]
    public async Task AC_VER_09_10_a_failure_before_commit_or_an_audit_failure_leaves_no_confirmation()
    {
        var failing = new SwitchableFailure();
        await using var world = await ArrangeAsync(services =>
            services.Replace(ServiceDescriptor.Singleton<IPatientCommandObserver>(failing)));
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        var patient = await RecordAsync(doctor, 1);
        var confirmed = await RecordAsync(doctor, 2, "Synthetic Second");
        AssertCode(await ConfirmAsync(doctor, confirmed, Confirmed(1, "Synthetic Second")), HttpStatusCode.OK);

        failing.Fail = true;
        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(1)), HttpStatusCode.InternalServerError);
        AssertCode(await RejectAsync(doctor, patient, 1), HttpStatusCode.InternalServerError);
        AssertCode(await WriteAsync(doctor, $"{Patients}/{confirmed}/quarantine", new { reason = "Synthetic doubt", expectedVersion = 2 }), HttpStatusCode.InternalServerError);
        failing.Fail = false;
        Assert.Equal(0, await EventsAsync(patient));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.review_cases"));
        Assert.Equal(1, await EventsAsync(confirmed));
        Assert.Equal("verified", await StatusOfAsync(confirmed));

        await ExecuteAsync("ALTER TABLE identity_access.access_audit ADD CONSTRAINT ck_test_refuse CHECK (false) NOT VALID");
        try
        {
            AssertCode(await ConfirmAsync(doctor, patient, Confirmed(1)), HttpStatusCode.ServiceUnavailable, "audit.unavailable");
        }
        finally
        {
            await ExecuteAsync("ALTER TABLE identity_access.access_audit DROP CONSTRAINT ck_test_refuse");
        }

        Assert.Equal(0, await EventsAsync(patient));
        Assert.Equal(1, await VersionOfAsync(patient));
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM patients.patient_revisions WHERE patient_id = '{patient}' AND action LIKE 'identity%'"));
    }

    private sealed class SwitchableFailure : IPatientCommandObserver
    {
        public volatile bool Fail;

        public Task BeforeCommitAsync(CancellationToken cancellationToken) =>
            Fail ? throw new InvalidOperationException("forced failure") : Task.CompletedTask;
    }
}
