using System.Net;
using DentalClinic.Api.Tests.Database;
using Npgsql;

namespace DentalClinic.Api.Tests.Identity;

/// <summary>AC-VER-12, 13, 14 and 16: database refusals, no implicit confirmation, no collateral change and history paging.</summary>
public sealed class IdentityEvidenceIntegrityTests(PostgresDatabaseFixture database) : ConfirmationTestBase(database)
{
    private const string Insert =
        "INSERT INTO patients.patient_identity_verifications (id, patient_id, patient_version, action, method, in_person_confirmed, full_name, date_of_birth, dob_precision, sex, actor_staff_id, idempotency_key, request_fingerprint, created_at_utc) VALUES ";

    [Fact]
    public async Task AC_VER_14_direct_sql_cannot_bypass_the_confirmation_rules()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        var patient = await RecordAsync(doctor, 1);
        var other = await RecordAsync(doctor, 2, "Synthetic Other");
        var bare = await RecordAsync(doctor, 3, "Synthetic Bare", dob: null, sex: null);
        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(1)), HttpStatusCode.OK);
        AssertCode(await ConfirmAsync(doctor, other, Confirmed(1, "Synthetic Other")), HttpStatusCode.OK);
        AssertCode(await CorrectAsync(doctor, patient, 2, "1990-04-03"), HttpStatusCode.OK);
        var otherEvent = (await RowsAsync($"SELECT id::text FROM patients.patient_identity_verifications WHERE patient_id = '{other}'")).Single();
        var olderEvent = (await RowsAsync($"SELECT id::text FROM patients.patient_identity_verifications WHERE patient_id = '{patient}' AND action = 'verified'")).Single();
        var before = await SnapshotAsync();

        string[] refused =
        [
            $"UPDATE patients.patients SET current_verification_id = '{otherEvent}' WHERE id = '{patient}'",
            $"UPDATE patients.patients SET current_verification_id = '{olderEvent}', version = version + 1 WHERE id = '{patient}'",
            $"UPDATE patients.patients SET date_of_birth = '1990-05-05', version = version + 1 WHERE id = '{patient}'",
            $"UPDATE patients.patients SET sex = 'male', version = version + 1 WHERE id = '{patient}'",
            $"UPDATE patients.patients SET full_name = 'Synthetic Tampered', version = version + 1 WHERE id = '{patient}'",
            $"UPDATE patients.patients SET identity_status = 'unverified', current_verification_id = NULL, version = version + 1 WHERE id = '{patient}'",
            $"UPDATE patients.patients SET identity_status = 'verified' WHERE id = '{bare}'",
            $"UPDATE patients.patients SET current_verification_id = NULL WHERE id = '{patient}'",
            $"{Insert} (gen_random_uuid(), '{patient}', 3, 'verified', 'in_person_patient_confirmation', true, '{Name}', '{Dob}', 'exact', 'female', gen_random_uuid(), 'dup-12345678', 'f', now())",
            $"{Insert} (gen_random_uuid(), '{patient}', 9, 'verified', 'in_person_patient_confirmation', true, '{Name}', '{Dob}', 'exact', 'female', gen_random_uuid(), 'gap-12345678', 'f', now())",
            $"{Insert} (gen_random_uuid(), '{bare}', 2, 'verified', 'in_person_patient_confirmation', true, '{Name}', '{Dob}', 'exact', 'female', gen_random_uuid(), 'alone-1234567', 'f', now())",
            $"UPDATE patients.patient_identity_verifications SET note = 'x' WHERE id = '{olderEvent}'",
            $"DELETE FROM patients.patient_identity_verifications WHERE id = '{olderEvent}'",
            "TRUNCATE patients.patient_identity_verifications CASCADE",
        ];
        foreach (var sql in refused)
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(sql));
            Assert.True(error.SqlState is "23514" or "23001" or "23503" or "23505" or "P0001" or "55000", $"{sql}: {error.SqlState} {error.MessageText}");
        }

        Assert.Equal(before, await SnapshotAsync());
        Assert.Equal("verified", await StatusOfAsync(patient));
    }

    [Fact]
    public async Task AC_VER_12_and_13_ordinary_flows_never_confirm_and_confirmation_changes_nothing_else()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        await ActivateSharingAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        using var reception = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);

        // Registration with every detail, a public booking, check-in, demographics, 002B name correction, archive and reactivation.
        var registered = await RecordAsync(reception, 1);
        var reference = await BookedReferenceAsync(world, Phone(2), "Synthetic Booked", Slot(0));
        var booked = await PatientOfAsync(reference);
        AssertCode(await StatusAsync(reception, reference, "checked_in", 1), HttpStatusCode.OK);
        AssertCode(await DemographicsAsync(reception, booked, await VersionOfAsync(booked), sex: "male"), HttpStatusCode.NoContent);
        AssertCode(await WriteAsync(reception, $"{Patients}/{registered}/name-correction",
            new { newName = Name + " Fixed", reason = "Synthetic typo", expectedVersion = 1, confirmedInPerson = true }), HttpStatusCode.NoContent);
        AssertCode(await WriteAsync(doctor, $"{Patients}/{registered}/archive", new { reason = "Synthetic", expectedVersion = 2 }), HttpStatusCode.NoContent);
        AssertCode(await WriteAsync(doctor, $"{Patients}/{registered}/reactivate", new { reason = "Synthetic", expectedVersion = 3 }), HttpStatusCode.NoContent);
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.patient_identity_verifications"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.patients WHERE identity_status = 'verified'"));
        Assert.Equal("unverified", await StatusOfAsync(booked));

        // Confirmation, correction, rejection and revocation leave every other table untouched.
        var collateral = await CollateralAsync();
        var version = await VersionOfAsync(booked);
        AssertCode(await RejectAsync(doctor, registered, 4), HttpStatusCode.OK);
        AssertCode(await ConfirmAsync(doctor, booked, Confirmed(version, "Synthetic Booked", sex: "male")), HttpStatusCode.OK);
        AssertCode(await CorrectAsync(doctor, booked, version + 1, "1990-04-03", "Synthetic Booked", "male"), HttpStatusCode.OK);
        AssertCode(await RevokeConfirmationAsync(doctor, booked, version + 2), HttpStatusCode.OK);
        Assert.Equal(collateral, await CollateralAsync());
    }

    [Fact]
    public async Task AC_VER_16_history_pages_every_event_newest_first_without_a_cap()
    {
        await using var world = await ArrangeAsync();
        await GateAsync();
        using var doctor = await StaffAsync(world.Factory, "doctor.one", ["doctor"]);
        var patient = await RecordAsync(doctor, 1);
        var other = await RecordAsync(doctor, 2, "Synthetic Other");
        AssertCode(await ConfirmAsync(doctor, patient, Confirmed(1)), HttpStatusCode.OK);
        for (var i = 0; i < 54; i++)
        {
            AssertCode(await CorrectAsync(doctor, patient, i + 2, i % 2 == 0 ? "1990-04-03" : Dob), HttpStatusCode.OK);
        }

        var url = $"{Patients}/{patient}/identity-verifications";
        var page = await doctor.SendAsync(HttpMethod.Get, url);
        AssertCode(page, HttpStatusCode.OK);
        Assert.Equal(20, page.Body.RootElement.GetProperty("items").GetArrayLength());
        Assert.False(page.Body.RootElement.TryGetProperty("total", out _));

        var seen = new List<int>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var response = await doctor.SendAsync(HttpMethod.Get, cursor is null ? $"{url}?limit=50" : $"{url}?limit=50&cursor={Uri.EscapeDataString(cursor)}");
            AssertCode(response, HttpStatusCode.OK);
            seen.AddRange(response.Body.RootElement.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("patientVersion").GetInt32()));
            var next = response.Body.RootElement.GetProperty("nextCursor");
            cursor = next.ValueKind == System.Text.Json.JsonValueKind.Null ? null : next.GetString();
            pages++;

            if (pages == 1)
            {
                // An event appended while paging appears on no later page and no event is repeated or skipped.
                AssertCode(await CorrectAsync(doctor, patient, 56, "1990-04-03"), HttpStatusCode.OK);
            }
        }
        while (cursor is not null);

        Assert.Equal(2, pages);
        Assert.Equal(Enumerable.Range(2, 55).Reverse(), seen);

        AssertCode(await doctor.SendAsync(HttpMethod.Get, $"{url}?limit=51"), HttpStatusCode.BadRequest, "patients.invalid_cursor");
        AssertCode(await doctor.SendAsync(HttpMethod.Get, $"{url}?limit=0"), HttpStatusCode.BadRequest, "patients.invalid_cursor");
        AssertCode(await doctor.SendAsync(HttpMethod.Get, $"{url}?cursor=not-a-cursor"), HttpStatusCode.BadRequest, "patients.invalid_cursor");
        var first = await doctor.SendAsync(HttpMethod.Get, $"{url}?limit=5");
        var foreign = first.Body.RootElement.GetProperty("nextCursor").GetString()!;
        AssertCode(await doctor.SendAsync(HttpMethod.Get, $"{Patients}/{other}/identity-verifications?cursor={Uri.EscapeDataString(foreign)}"),
            HttpStatusCode.BadRequest, "patients.invalid_cursor");
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit a WHERE detail = 'identity_history' AND a::text ILIKE '%Synthetic%'"));
    }

    private async Task<string> SnapshotAsync() => string.Join("|", await RowsAsync(
        "SELECT md5(coalesce(string_agg(t::text, ',' ORDER BY t.id), '')) FROM patients.patients t " +
        "UNION ALL SELECT md5(coalesce(string_agg(t::text, ',' ORDER BY t.id), '')) FROM patients.patient_identity_verifications t " +
        "UNION ALL SELECT count(*)::text FROM patients.patient_revisions"));

    private async Task<string> CollateralAsync()
    {
        string[] tables =
        [
            "patients.contact_points", "patients.channel_grants", "patients.verification_proofs", "patients.management_proofs", "booking.appointments", "booking.appointment_subjects",
        ];
        var parts = new List<string>();
        foreach (var table in tables)
        {
            parts.AddRange(await RowsAsync($"SELECT md5(coalesce(string_agg(t::text, ',' ORDER BY t::text), '')) FROM {table} t"));
        }

        parts.AddRange(await RowsAsync("SELECT string_agg(id::text || ':' || coalesce(record_number::text, ''), ',' ORDER BY id) FROM patients.patients"));
        return string.Join("|", parts);
    }
}
