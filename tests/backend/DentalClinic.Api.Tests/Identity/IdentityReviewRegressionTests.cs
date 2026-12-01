using System.Net;
using DentalClinic.Api.Tests.Admin;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Features.CreateAppointment;
using DentalClinic.Modules.Booking.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DentalClinic.Api.Tests.Identity;

/// <summary>
/// Issue #44 Phase A: deterministic evidence for the open review notes on the merged EDHR-002B baseline (PR #43), on
/// real PostgreSQL with synthetic data only.
/// </summary>
public sealed class IdentityReviewRegressionTests(PostgresDatabaseFixture database) : IdentityTestBase(database)
{
    private const string Appointments = "/api/admin/appointments";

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
            allowPhoneSelfService = allow ? true : (bool?)null,
            grantReason = allow ? "Synthetic in-person consent" : null,
        };

    private async Task<Guid> RecordNamedAsync(string name) =>
        Guid.Parse((await RowsAsync($"SELECT id::text FROM patients.patients WHERE full_name = '{name}'")).Single());

    /// <summary>A staff-created record that holds <paramref name="phone"/> as a contact only (no grant).</summary>
    private async Task<Guid> ContactOnlyRecordAsync(World world, AdminBrowser staff, string phone, string start)
    {
        AssertCode(await WriteAsync(staff, Appointments, StaffBody(world, start, "Contact Only Synthetic", phone, createNew: true)),
            HttpStatusCode.Created);
        var id = await RecordNamedAsync("Contact Only Synthetic");
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM patients.channel_grants WHERE patient_id = '{id}'"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.contact_points WHERE patient_id = '{id}' AND value = '{phone}'"));
        return id;
    }

    // ---- Note 1: before activation no staff path may attach a phone to a second record, contact or grant ----

    [Fact]
    public async Task Before_activation_no_staff_path_gives_a_phone_held_only_as_a_contact_to_another_record()
    {
        await using var world = await ArrangeAsync();
        var other = await PatientOfAsync(await BookedReferenceAsync(world, Phone(2), "Other Synthetic", Slot(0)));
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var holder = await ContactOnlyRecordAsync(world, staff, Phone(1), Slot(1));

        AssertCode(await WriteAsync(staff, Appointments, StaffBody(world, Slot(2), "Other Synthetic", Phone(1), other, allow: true)),
            HttpStatusCode.Conflict, "patients.phone_sharing_not_enabled");
        AssertCode(await ChangePhoneAsync(staff, other, Phone(2), Phone(1)),
            HttpStatusCode.Conflict, "patients.phone_sharing_not_enabled");

        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM patients.channel_grants WHERE phone_e164 = '{Phone(1)}'"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.contact_points WHERE value = '{Phone(1)}'"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.channel_grants WHERE patient_id = '{other}' AND revoked_at_utc IS NULL"));
        Assert.Equal(2, await ScalarAsync("SELECT count(*) FROM booking.appointments"));

        // The record that already holds the number can still be granted it explicitly: the contact itself gave nothing.
        AssertCode(await WriteAsync(staff, Appointments,
            StaffBody(world, Slot(3), "Contact Only Synthetic", Phone(1), holder, allow: true)), HttpStatusCode.Created);
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.channel_grants WHERE phone_e164 = '{Phone(1)}' AND patient_id = '{holder}'"));
    }

    [Fact]
    public async Task Ending_the_contact_frees_the_number_for_another_record()
    {
        await using var world = await ArrangeAsync();
        var other = await PatientOfAsync(await BookedReferenceAsync(world, Phone(2), "Other Synthetic", Slot(0)));
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var holder = await ContactOnlyRecordAsync(world, staff, Phone(1), Slot(1));

        AssertCode(await RevokeAsync(staff, holder, Phone(1)), HttpStatusCode.NoContent);

        AssertCode(await ChangePhoneAsync(staff, other, Phone(2), Phone(1)), HttpStatusCode.NoContent);
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.channel_grants WHERE phone_e164 = '{Phone(1)}' AND patient_id = '{other}' AND revoked_at_utc IS NULL"));
    }

    [Fact]
    public async Task After_activation_a_contact_only_holder_no_longer_blocks_a_grant()
    {
        await using var world = await ArrangeAsync();
        var other = await PatientOfAsync(await BookedReferenceAsync(world, Phone(2), "Other Synthetic", Slot(0)));
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        await ContactOnlyRecordAsync(world, staff, Phone(1), Slot(1));
        await ActivateSharingAsync();

        AssertCode(await ChangePhoneAsync(staff, other, Phone(2), Phone(1)), HttpStatusCode.NoContent);
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.channel_grants WHERE phone_e164 = '{Phone(1)}' AND patient_id = '{other}' AND revoked_at_utc IS NULL"));
    }

    // ---- Note 2: a first online booking beside a contact-only record is surfaced, never merged or granted ----

    [Fact]
    public async Task Concurrent_first_bookings_beside_a_contact_only_record_create_one_record_and_one_case()
    {
        await using var world = await ArrangeAsync();
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        await ContactOnlyRecordAsync(world, staff, Phone(1), Slot(0));
        var codes = new List<(Guid Challenge, string Code)>();
        for (var i = 0; i < 15; i++)
        {
            codes.Add(await SendCodeAsync(world, Phone(1)));
        }

        var results = await Task.WhenAll(codes.Select(c =>
            PostAsync(world.Client, "/api/otp/verify", new { challengeId = c.Challenge, code = c.Code, fullName = "Online Synthetic" })));

        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.Equal(2, await ScalarAsync("SELECT count(*) FROM patients.patients"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.review_cases"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.review_cases WHERE signal = 'contact_only_record' AND occurrences = 1"));
    }

    [Theory]
    [InlineData("Contact Only Synthetic")]
    [InlineData("Unrelated Synthetic")]
    public async Task A_first_online_booking_beside_a_contact_only_record_opens_a_review_case_and_grants_it_nothing(string typedName)
    {
        await using var world = await ArrangeAsync();
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var holder = await ContactOnlyRecordAsync(world, staff, Phone(1), Slot(0));

        // BookingTokenAsync asserts the same public response shape as every other verification.
        var (status, booked) = await BookAsync(world, await BookingTokenAsync(world, Phone(1), typedName), Slot(1));
        Assert.Equal(HttpStatusCode.Created, status);
        var created = await PatientOfAsync(booked.RootElement.GetProperty("reference").GetString()!);

        Assert.NotEqual(holder, created);
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM patients.channel_grants WHERE patient_id = '{holder}'"));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM patients.review_cases WHERE patient_id = '{created}' AND kind = 'legacy_ambiguous' " +
            $"AND signal = 'contact_only_record' AND status = 'open' AND phone_e164 = '{Phone(1)}'"));

        // Later verifications use the granted record and do not pile up cases for the same ambiguity.
        await BookingTokenAsync(world, Phone(1), typedName);
        Assert.Equal(2, await ScalarAsync("SELECT count(*) FROM patients.patients"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.review_cases"));
    }

    [Fact]
    public async Task A_first_online_booking_of_an_unheld_or_released_number_opens_no_case()
    {
        await using var world = await ArrangeAsync();
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var holder = await ContactOnlyRecordAsync(world, staff, Phone(1), Slot(0));
        AssertCode(await RevokeAsync(staff, holder, Phone(1)), HttpStatusCode.NoContent);

        await BookingTokenAsync(world, Phone(1), "Released Synthetic");
        await BookingTokenAsync(world, Phone(2), "Fresh Synthetic");

        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.review_cases"));
    }

    // ---- Note 3: a phone change never keeps another number's authority without an explicit, evidenced decision ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_change_that_names_no_granted_old_number_needs_an_explicit_keep_decision(bool nameContactOnlyNumber)
    {
        await using var world = await ArrangeAsync();
        var patient = await PatientOfAsync(await BookedReferenceAsync(world, Phone(1), "Silent Synthetic", Slot(0)));
        string? oldPhone = null;
        if (nameContactOnlyNumber)
        {
            await ExecuteAsync(
                "INSERT INTO patients.contact_points (id, patient_id, kind, value, belongs_to, is_primary, created_at_utc) " +
                $"VALUES (gen_random_uuid(), '{patient}', 'phone', '{Phone(3)}', 'unknown', false, now())");
            oldPhone = Phone(3);
        }

        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);

        AssertCode(await ChangePhoneAsync(staff, patient, oldPhone, Phone(2)),
            HttpStatusCode.Conflict, "patients.grant_decision_required");
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.channel_changes"));
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM patients.channel_grants WHERE phone_e164 = '{Phone(2)}'"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.patients WHERE id = '{patient}' AND version = 1"));

        // The deliberate, versioned keep: reason stored as evidence and a distinct audit code.
        AssertCode(await ChangePhoneAsync(staff, patient, oldPhone, Phone(2), keep: true), HttpStatusCode.NoContent);
        Assert.Equal(2, await ScalarAsync($"SELECT count(*) FROM patients.channel_grants WHERE patient_id = '{patient}' AND revoked_at_utc IS NULL"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.channel_changes WHERE kept_old_grant_reason IS NOT NULL"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit WHERE detail = 'phone_change_keep_old'"));
    }

    [Fact]
    public async Task Naming_the_granted_old_number_revokes_it_by_default()
    {
        await using var world = await ArrangeAsync();
        var patient = await PatientOfAsync(await BookedReferenceAsync(world, Phone(1), "Revoking Synthetic", Slot(0)));
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);

        AssertCode(await ChangePhoneAsync(staff, patient, Phone(1), Phone(2)), HttpStatusCode.NoContent);

        Assert.Equal([Phone(2)], await RowsAsync(
            $"SELECT phone_e164 FROM patients.channel_grants WHERE patient_id = '{patient}' AND revoked_at_utc IS NULL"));
    }

    [Fact]
    public async Task Keeping_when_no_other_number_has_a_grant_records_no_kept_grant()
    {
        await using var world = await ArrangeAsync();
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var holder = await ContactOnlyRecordAsync(world, staff, Phone(1), Slot(0));

        AssertCode(await ChangePhoneAsync(staff, holder, null, Phone(2), keep: true), HttpStatusCode.NoContent);

        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.channel_changes WHERE kept_old_grant_reason IS NULL"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM patients.channel_changes WHERE kept_old_grant_reason IS NOT NULL"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit WHERE detail = 'phone_change'"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit WHERE detail = 'phone_change_keep_old'"));
    }

    // ---- Note 4: after activation a proof issued before a quarantine books nothing new ----

    private async Task<(Guid Patient, string Token)> ProofThenRecordAsync(World world)
    {
        await BookingTokenAsync(world, Phone(1), "Quarantine Synthetic");
        var token = await BookingTokenAsync(world, Phone(1), "Quarantine Synthetic");
        return (await RecordNamedAsync("Quarantine Synthetic"), token);
    }

    private async Task<AdminResponse> QuarantineAsync(AdminBrowser staff, Guid patient) =>
        await WriteAsync(staff, $"/api/admin/patients/{patient}/quarantine",
            new { reason = "Synthetic mix", expectedVersion = await VersionOfAsync(patient) });

    [Fact]
    public async Task After_activation_an_older_proof_cannot_book_a_quarantined_record_but_a_committed_booking_replays()
    {
        await using var world = await ArrangeAsync();
        var committedToken = await BookingTokenAsync(world, Phone(1), "Quarantine Synthetic");
        var key = NewKey();
        var (created, committed) = await BookAsync(world, committedToken, Slot(0), key);
        Assert.Equal(HttpStatusCode.Created, created);
        var (patient, unused) = await ProofThenRecordAsync(world);
        await ActivateSharingAsync();
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        AssertCode(await QuarantineAsync(staff, patient), HttpStatusCode.NoContent);

        AssertProblem(await BookAsync(world, unused, Slot(1)), HttpStatusCode.Unauthorized, "booking.verification_required");

        var (replayed, body) = await BookAsync(world, committedToken, Slot(0), key);
        Assert.True(replayed is HttpStatusCode.OK or HttpStatusCode.Created, body.RootElement.ToString());
        Assert.Equal(committed.RootElement.GetProperty("reference").GetString(), body.RootElement.GetProperty("reference").GetString());
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.appointments"));

        // Verifying again books under a distinct provisional record.
        var (again, next) = await BookAsync(world, await BookingTokenAsync(world, Phone(1), "Quarantine Synthetic"), Slot(1));
        Assert.Equal(HttpStatusCode.Created, again);
        Assert.NotEqual(patient, await PatientOfAsync(next.RootElement.GetProperty("reference").GetString()!));
    }

    [Fact]
    public async Task Before_activation_a_quarantined_record_still_books_as_approved()
    {
        await using var world = await ArrangeAsync();
        var (patient, token) = await ProofThenRecordAsync(world);
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        AssertCode(await QuarantineAsync(staff, patient), HttpStatusCode.NoContent);

        var (status, booked) = await BookAsync(world, token, Slot(0));

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(patient, await PatientOfAsync(booked.RootElement.GetProperty("reference").GetString()!));
    }

    [Fact]
    public async Task A_quarantine_committed_during_a_booking_attempt_wins()
    {
        World? world = null;
        AdminBrowser? staff = null;
        Guid patient = default;
        var race = false;
        await using var arranged = world = await ArrangeAsync(services => services.Replace(ServiceDescriptor.Singleton<IBookingAttemptObserver>(
            new BookingHook(async () =>
            {
                if (race)
                {
                    // The record is not yet locked: the quarantine commits, and the attempt must see it.
                    AssertCode(await QuarantineAsync(staff!, patient), HttpStatusCode.NoContent);
                }
            }))));
        var (record, token) = await ProofThenRecordAsync(world);
        patient = record;
        await ActivateSharingAsync();
        using var signedIn = staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        race = true;

        AssertProblem(await BookAsync(world, token, Slot(0)), HttpStatusCode.Unauthorized, "booking.verification_required");
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM booking.appointments"));
    }

    [Fact]
    public async Task A_booking_attempt_waits_for_an_uncommitted_quarantine_and_then_refuses()
    {
        await using var world = await ArrangeAsync();
        var (patient, token) = await ProofThenRecordAsync(world);
        await ActivateSharingAsync();

        Task<(HttpStatusCode Status, System.Text.Json.JsonDocument Body)> booking;
        await using (var holder = await OpenConnectionAsync())
        {
            await using var transaction = await holder.BeginTransactionAsync(Ct);
            await ExecuteAsync(holder, $"UPDATE patients.patients SET identity_status = 'quarantined' WHERE id = '{patient}'");
            booking = BookAsync(world, token, Slot(0));
            await WaitForLockWaitAsync();
            await transaction.CommitAsync(Ct);
        }

        AssertProblem(await booking, HttpStatusCode.Unauthorized, "booking.verification_required");
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM booking.appointments"));
    }

    // ---- PR #43 stated choices not covered by an existing test ----

    [Fact]
    public async Task After_activation_an_ambiguous_name_gets_one_distinct_record_that_repeats_reuse()
    {
        await using var world = await ArrangeAsync();
        await BookingTokenAsync(world, Phone(1), "Twin Synthetic");
        await ActivateSharingAsync();
        // A second granted record with the same name (synthetic arrangement).
        await ExecuteAsync(
            "WITH p AS (INSERT INTO patients.patients (id, full_name, created_at_utc, updated_at_utc, registered_via) " +
            "VALUES (gen_random_uuid(), 'Twin Synthetic', now(), now(), 'otp') RETURNING id) " +
            "INSERT INTO patients.channel_grants (id, patient_id, phone_e164, source, granted_at_utc) " +
            $"SELECT gen_random_uuid(), id, '{Phone(1)}', 'otp', timestamptz '2029-01-01 00:00:00+00' FROM p");

        await BookingTokenAsync(world, Phone(1), "Twin Synthetic");
        await BookingTokenAsync(world, Phone(1), "Twin Synthetic");

        Assert.Equal(3, await ScalarAsync("SELECT count(*) FROM patients.patients"));
        Assert.Equal(1, await ScalarAsync(
            "SELECT count(*) FROM patients.review_cases WHERE signal = 'ambiguous_name' AND kind = 'provisional_booking'"));
    }

    [Fact]
    public async Task A_confirmation_goes_to_the_records_primary_contact_not_an_entered_ungranted_number()
    {
        await using var world = await ArrangeAsync();
        var patient = await PatientOfAsync(await BookedReferenceAsync(world, Phone(1), "Primary Synthetic", Slot(0)));
        using var staff = await StaffAsync(world.Factory, "reception.one", ["receptionist"]);
        var booked = await WriteAsync(staff, Appointments, StaffBody(world, Slot(1), "Primary Synthetic", Phone(2), patient));
        AssertCode(booked, HttpStatusCode.Created);
        Assert.False(booked.Body.RootElement.GetProperty("onlineSelfService").GetBoolean());

        world.Clock.Advance(TimeSpan.FromSeconds(1));
        await using var scope = world.Factory.Services.CreateAsyncScope();
        Assert.Equal(2, await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchBatchAsync("test-worker", Ct));

        Assert.Equal(2, Inbox(world.Factory).Confirmations.Count);
        Assert.All(Inbox(world.Factory).Confirmations, c => Assert.EndsWith(Phone(1)[^4..], c.MaskedPhone, StringComparison.Ordinal));
    }

    private sealed class BookingHook(Func<Task> action) : IBookingAttemptObserver
    {
        public Task OnLocksAcquiredAsync(int attempt, CancellationToken cancellationToken) => action();
    }
}
