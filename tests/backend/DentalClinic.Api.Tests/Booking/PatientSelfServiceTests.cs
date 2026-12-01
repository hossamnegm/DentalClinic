using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DentalClinic.Api.Tests.Admin;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Features.AdminAppointments;
using DentalClinic.Modules.Booking.Features.PatientSelfService;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace DentalClinic.Api.Tests.Booking;

/// <summary>
/// MVP-009 patient self-service (DEC-022) on real PostgreSQL. "Now" is Saturday 2030-01-05 12:00 Cairo (10:00Z); the
/// booking under test is Sunday 10:00 Cairo (08:00Z), 22 hours ahead. Phones are fictional (+1555 01xx xxxx).
/// </summary>
public sealed class PatientSelfServiceTests(PostgresDatabaseFixture database) : AdminTestBase(database)
{
    private const string Ten = "2030-01-06T08:00:00Z";
    private const string Eleven = "2030-01-06T09:00:00Z";
    private const string OwnerName = "Original Owner Name";
    private static readonly DateTime TenUtc = new(2030, 1, 6, 8, 0, 0, DateTimeKind.Utc);

    private sealed record Seeded(ApiFactory Factory, HttpClient Client, string Reference, string Phone, Guid Doctor, Guid Service, CapturingLoggerProvider Logs)
        : IAsyncDisposable
    {
        public ManualTimeProvider Clock => (ManualTimeProvider)Factory.Services.GetRequiredService<TimeProvider>();

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private sealed record Response(HttpStatusCode Status, JsonDocument Body, HttpResponseMessage Raw)
    {
        public string? Code => Body.RootElement.ValueKind == JsonValueKind.Object && Body.RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;

        public string Text => Body.RootElement.GetRawText();
    }

    private async Task<Seeded> SeedAsync(Action<IServiceCollection>? configure = null, int phone = 900)
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(duration: 30, buffer: 15, weekday: 0, start: "10:00", end: "13:00");
        var logs = new CapturingLoggerProvider();
        var factory = DevFactory(configure: services =>
        {
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logs);
            configure?.Invoke(services);
        });
        var client = factory.CreateClient();
        var reference = await BookAsync(factory, client, doctor, service, Ten, Phone(phone), OwnerName);
        return new Seeded(factory, client, reference, Phone(phone), doctor, service, logs);
    }

    private static async Task<string> BookAsync(ApiFactory factory, HttpClient client, Guid doctor, Guid service, string start, string phone, string name)
    {
        var token = await VerifyPhoneAsync(factory, client, phone, name);
        var response = await PostAsync(client, "/api/appointments", Booking(doctor, service, start, token), NewKey());
        Assert.True(response.Status == HttpStatusCode.Created, $"booking {start}: {(int)response.Status} {response.Body.RootElement}");
        return response.Body.RootElement.GetProperty("reference").GetString()!;
    }

    private static async Task<Response> SendAsync(HttpClient client, string path, object body, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return new Response(response.StatusCode, JsonDocument.Parse(text.Length == 0 ? "{}" : text), response);
    }

    /// <summary>OTP for managing <paramref name="reference"/>: send (after the resend cooldown) + verify-management.</summary>
    private static async Task<string> ManageTokenAsync(Seeded s, string reference, string? phone = null, HttpClient? client = null)
    {
        phone ??= s.Phone;
        client ??= s.Client;
        s.Clock.Advance(TimeSpan.FromSeconds(61)); // past the per-phone resend cooldown
        var (sendStatus, sent) = await PostAsync(client, "/api/otp/send", new { phone });
        Assert.Equal(HttpStatusCode.Accepted, sendStatus);
        var challengeId = sent.RootElement.GetProperty("challengeId").GetGuid();
        var code = Inbox(s.Factory).LatestCode(phone, ClockNow(s.Factory))!.Code;
        var verified = await SendAsync(client, "/api/otp/verify-management", new { challengeId, code, bookingReference = reference });
        Assert.True(verified.Status == HttpStatusCode.OK, verified.Text);
        AssertNoStore(verified.Raw);
        return verified.Body.RootElement.GetProperty("managementToken").GetString()!;
    }

    private static Task<Response> LookupAsync(Seeded s, string reference, string? token) =>
        SendAsync(s.Client, "/api/manage-booking/lookup", new { reference, managementToken = token });

    private static Task<Response> CancelAsync(Seeded s, string reference, string? token, int expectedVersion = 1, string? key = null, HttpClient? client = null) =>
        SendAsync(client ?? s.Client, "/api/manage-booking/cancel", new { reference, managementToken = token, expectedVersion }, key ?? NewKey());

    private Task<long> RowsAsync(string where) => ScalarAsync("SELECT count(*) FROM " + where);

    private static void AssertProblem(Response response, HttpStatusCode status, string code)
    {
        Assert.True(response.Status == status && response.Code == code, $"expected {(int)status} {code}, got {(int)response.Status} {response.Text}");
    }

    private Task AssertUntouchedAsync(string reference) => Task.WhenAll(
        AssertRowsAsync(1, $"booking.appointments WHERE reference = '{reference}' AND status = 'confirmed' AND version = 1"),
        AssertRowsAsync(1, "booking.calendar_entries WHERE is_active"),
        AssertRowsAsync(0, "booking.appointment_history"),
        AssertRowsAsync(0, "booking.patient_operations"),
        AssertRowsAsync(0, "booking.outbox_messages WHERE type <> 'booking.appointment_confirmed.v1'"));

    private async Task AssertRowsAsync(long expected, string where) => Assert.Equal(expected, await RowsAsync(where));

    [Fact]
    public async Task Verified_owner_sees_only_that_booking_cancels_it_atomically_as_the_patient_and_replays_exactly_once()
    {
        await using var s = await SeedAsync();
        var token = await ManageTokenAsync(s, s.Reference.ToLowerInvariant()); // case-insensitive reference

        var lookup = await LookupAsync(s, " " + s.Reference.ToLowerInvariant() + " ", token);
        Assert.True(lookup.Status == HttpStatusCode.OK, lookup.Text);
        AssertNoStore(lookup.Raw);
        var b = lookup.Body.RootElement;
        Assert.Equal(s.Reference, b.GetProperty("reference").GetString());
        Assert.Equal("confirmed", b.GetProperty("status").GetString());
        Assert.Equal(1, b.GetProperty("version").GetInt32());
        Assert.Equal("2030-01-06T10:00:00+02:00", b.GetProperty("startLocal").GetString());
        Assert.Equal("2030-01-06T10:30:00+02:00", b.GetProperty("appointmentEndLocal").GetString());
        Assert.Equal("2030-01-06T04:00:00+02:00", b.GetProperty("cancellationDeadlineLocal").GetString());
        Assert.Equal("Africa/Cairo", b.GetProperty("timeZone").GetString());
        Assert.True(b.GetProperty("canCancel").GetBoolean());
        Assert.Equal(6, b.GetProperty("minimumNoticeHours").GetInt32());
        Assert.False(string.IsNullOrEmpty(b.GetProperty("doctorName").GetString()));
        foreach (var leak in new[] { OwnerName, s.Phone, s.Doctor.ToString(), s.Service.ToString(), "patientId", "calendarEntryId", "verificationProofId" })
        {
            Assert.DoesNotContain(leak, lookup.Text, StringComparison.OrdinalIgnoreCase);
        }

        var key = NewKey();
        var cancel = await CancelAsync(s, s.Reference, token, key: key);
        Assert.True(cancel.Status == HttpStatusCode.OK, cancel.Text);
        AssertNoStore(cancel.Raw);
        Assert.Equal("cancelled", cancel.Body.RootElement.GetProperty("status").GetString());
        Assert.Equal(2, cancel.Body.RootElement.GetProperty("version").GetInt32());

        var patientId = (Guid)(await ScalarObjectAsync($"SELECT patient_id FROM booking.appointments WHERE reference = '{s.Reference}'"))!;
        await AssertRowsAsync(1, $"booking.appointments WHERE status = 'cancelled' AND version = 2");
        await AssertRowsAsync(0, "booking.calendar_entries WHERE is_active");
        await AssertRowsAsync(1, $"booking.appointment_history WHERE actor = 'patient' AND patient_actor_id = '{patientId}' AND staff_account_id IS NULL AND action = 'cancelled' AND version_after = 2 AND reason IS NULL");
        await AssertRowsAsync(1, "booking.patient_operations");
        await AssertRowsAsync(1, "booking.outbox_messages WHERE type = 'booking.appointment_cancelled.v1' AND status = 'pending' AND payload->>'actor' = 'patient'");
        var payload = (string)(await ScalarObjectAsync("SELECT payload::text FROM booking.outbox_messages WHERE type = 'booking.appointment_cancelled.v1'"))!;
        Assert.DoesNotContain(s.Phone, payload, StringComparison.Ordinal);
        Assert.DoesNotContain(OwnerName, payload, StringComparison.Ordinal);
        Assert.DoesNotContain(token, payload, StringComparison.Ordinal);

        // Lost response → exact retry: the stored result, no second write.
        var replay = await CancelAsync(s, s.Reference, token, key: key);
        Assert.Equal(HttpStatusCode.OK, replay.Status);
        Assert.Equal("true", replay.Raw.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(cancel.Text, replay.Text);
        // A new key after success is not a second cancellation either.
        AssertProblem(await CancelAsync(s, s.Reference, token, expectedVersion: 2), HttpStatusCode.Conflict, "booking.appointment_already_cancelled");
        await AssertRowsAsync(1, "booking.appointment_history");
        await AssertRowsAsync(1, "booking.outbox_messages WHERE type = 'booking.appointment_cancelled.v1'");

        // Patient untouched: same single row, same name. The lookup now reports the cancelled state.
        await AssertRowsAsync(1, $"patients.patients WHERE full_name = '{OwnerName}'");
        await AssertRowsAsync(1, "patients.patients");
        var after = (await LookupAsync(s, s.Reference, token)).Body.RootElement;
        Assert.Equal("cancelled", after.GetProperty("status").GetString());
        Assert.False(after.GetProperty("canCancel").GetBoolean());
        Assert.Equal("cancelled", after.GetProperty("cancelBlockedReason").GetString());

        // The slot is free again; the exclusion constraint still guards it.
        await BookAsync(s.Factory, s.Client, s.Doctor, s.Service, Ten, Phone(901), "Next Patient");
        s.Clock.Advance(TimeSpan.FromSeconds(61));
        var token3 = await VerifyPhoneAsync(s.Factory, s.Client, Phone(902));
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(s.Client, "/api/appointments", Booking(s.Doctor, s.Service, Ten, token3), NewKey())).Status);

        // Staff see the patient as the actor, with no staff id.
        await ProvisionAsync(s.Factory);
        using var admin = await SignedInAsync(s.Factory);
        var history = (await admin.GetAsync($"/api/admin/appointments/{s.Reference}")).Body.RootElement.GetProperty("history").EnumerateArray().Single();
        Assert.Equal("patient", history.GetProperty("actor").GetString());
        Assert.Equal(JsonValueKind.Null, history.GetProperty("staffAccountId").ValueKind);

        // Nothing sensitive was logged.
        var logs = string.Join('\n', s.Logs.Messages);
        foreach (var secret in new[] { s.Phone, OwnerName, token, key })
        {
            Assert.DoesNotContain(secret, logs, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Neither_verification_renames_a_patient_and_management_verification_never_creates_one()
    {
        await using var s = await SeedAsync();

        // A phone with no patient verifies "successfully" (same response shape), but the proof matches nothing.
        var stranger = await ManageTokenAsync(s, s.Reference, Phone(950));
        AssertProblem(await LookupAsync(s, s.Reference, stranger), HttpStatusCode.NotFound, "booking.manage_booking_not_found");
        AssertProblem(await CancelAsync(s, s.Reference, stranger), HttpStatusCode.NotFound, "booking.manage_booking_not_found");
        await AssertRowsAsync(1, "patients.patients");
        await AssertRowsAsync(0, $"patients.patients WHERE phone_e164 = '{Phone(950)}'");

        _ = await ManageTokenAsync(s, s.Reference);
        await AssertRowsAsync(1, $"patients.patients WHERE full_name = '{OwnerName}'");
        await AssertRowsAsync(2, "patients.management_proofs");
        await AssertRowsAsync(1, "patients.verification_proofs"); // only the booking's own proof

        // OD-ID-01: booking verification with another name never renames. Before sharing activation the sole record is
        // reused and the mismatch is flagged for review.
        s.Clock.Advance(TimeSpan.FromSeconds(61));
        _ = await VerifyPhoneAsync(s.Factory, s.Client, s.Phone, "Declared By Booking Flow");
        await AssertRowsAsync(1, "patients.patients");
        await AssertRowsAsync(1, $"patients.patients WHERE full_name = '{OwnerName}'");
        await AssertRowsAsync(1, "patients.review_cases WHERE kind = 'name_mismatch' AND declared_name = 'Declared By Booking Flow' AND status = 'open'");
        await AssertUntouchedAsync(s.Reference);
    }

    [Fact]
    public async Task Unknown_reference_other_patients_booking_and_unowned_phone_are_indistinguishable()
    {
        await using var s = await SeedAsync();
        var other = await BookAsync(s.Factory, s.Client, s.Doctor, s.Service, Eleven, Phone(960), "Other Patient");
        const string unknown = "DC-00000-00000";

        var otherToken = await ManageTokenAsync(s, other);
        var answers = new List<Response>
        {
            await LookupAsync(s, unknown, await ManageTokenAsync(s, unknown)),                // owner phone, unknown reference
            await LookupAsync(s, other, otherToken),                                          // owner phone, someone else's booking
            await LookupAsync(s, s.Reference, await ManageTokenAsync(s, s.Reference, Phone(961))), // phone without patient
        };

        Assert.All(answers, a => AssertProblem(a, HttpStatusCode.NotFound, "booking.manage_booking_not_found"));
        Assert.Single(answers.Select(a => a.Body.RootElement.GetProperty("title").GetString() + "|" + a.Body.RootElement.GetProperty("detail").GetString()).Distinct());
        Assert.All(answers, a => Assert.DoesNotContain("Other Patient", a.Text, StringComparison.Ordinal));
        AssertProblem(await CancelAsync(s, other, otherToken), HttpStatusCode.NotFound, "booking.manage_booking_not_found");
        await AssertRowsAsync(2, "booking.appointments WHERE status = 'confirmed' AND version = 1");
    }

    [Fact]
    public async Task Reference_alone_wrong_reference_token_and_cross_purpose_proofs_are_rejected()
    {
        await using var s = await SeedAsync();
        var other = await BookAsync(s.Factory, s.Client, s.Doctor, s.Service, Eleven, Phone(970), "Second Patient");

        AssertProblem(await LookupAsync(s, s.Reference, null), HttpStatusCode.BadRequest, "booking.invalid_manage_request");
        AssertProblem(await CancelAsync(s, s.Reference, null), HttpStatusCode.BadRequest, "booking.invalid_manage_request");
        AssertProblem(await LookupAsync(s, s.Reference, new string('A', 43)), HttpStatusCode.Unauthorized, "booking.manage_verification_required");
        AssertProblem(await LookupAsync(s, "not-a-reference", new string('A', 43)), HttpStatusCode.BadRequest, "booking.invalid_manage_request");

        // A booking-creation proof is not a management proof.
        s.Clock.Advance(TimeSpan.FromSeconds(61));
        var bookingProof = await VerifyPhoneAsync(s.Factory, s.Client, s.Phone, OwnerName);
        AssertProblem(await LookupAsync(s, s.Reference, bookingProof), HttpStatusCode.Unauthorized, "booking.manage_verification_required");
        AssertProblem(await CancelAsync(s, s.Reference, bookingProof), HttpStatusCode.Unauthorized, "booking.manage_verification_required");

        // A management proof is bound to its reference, and is never a booking proof.
        var manage = await ManageTokenAsync(s, s.Reference);
        AssertProblem(await LookupAsync(s, other, manage), HttpStatusCode.Unauthorized, "booking.manage_verification_required");
        AssertProblem(await CancelAsync(s, other, manage), HttpStatusCode.Unauthorized, "booking.manage_verification_required");
        var book = await PostAsync(s.Client, "/api/appointments", Booking(s.Doctor, s.Service, "2030-01-06T10:00:00Z", manage), NewKey());
        AssertProblem(new Response(book.Status, book.Body, new HttpResponseMessage()), HttpStatusCode.Unauthorized, "booking.verification_required");

        // A missing or weak Idempotency-Key is refused before anything else.
        AssertProblem(await SendAsync(s.Client, "/api/manage-booking/cancel", new { reference = s.Reference, managementToken = manage, expectedVersion = 1 }),
            HttpStatusCode.BadRequest, "booking.idempotency_key_required");
        await AssertRowsAsync(2, "booking.appointments WHERE status = 'confirmed' AND version = 1");
        await AssertRowsAsync(0, "booking.appointment_history");
    }

    [Fact]
    public async Task An_expired_management_proof_authorizes_nothing_new_but_still_replays_a_committed_cancellation()
    {
        await using var s = await SeedAsync();
        var token = await ManageTokenAsync(s, s.Reference);
        var key = NewKey();
        var first = await CancelAsync(s, s.Reference, token, key: key);
        Assert.Equal(HttpStatusCode.OK, first.Status);

        s.Clock.Advance(TimeSpan.FromMinutes(16)); // proof lifetime is 15 minutes in the test policy

        AssertProblem(await LookupAsync(s, s.Reference, token), HttpStatusCode.Unauthorized, "booking.manage_verification_required");
        AssertProblem(await CancelAsync(s, s.Reference, token, key: NewKey()), HttpStatusCode.Unauthorized, "booking.manage_verification_required");
        var replay = await CancelAsync(s, s.Reference, token, key: key);
        Assert.Equal(HttpStatusCode.OK, replay.Status);
        Assert.Equal(first.Text, replay.Text);
        await AssertRowsAsync(1, "booking.appointment_history");
    }

    [Fact]
    public async Task An_expired_proof_cannot_start_a_cancellation()
    {
        await using var s = await SeedAsync();
        var token = await ManageTokenAsync(s, s.Reference);
        s.Clock.Advance(TimeSpan.FromMinutes(15));

        AssertProblem(await CancelAsync(s, s.Reference, token), HttpStatusCode.Unauthorized, "booking.manage_verification_required");
        await AssertUntouchedAsync(s.Reference);
    }

    [Theory]
    [InlineData(0, true)]  // exactly six hours before the start: allowed
    [InlineData(1, false)] // one second less: refused
    public async Task The_six_hour_rule_is_decided_by_the_server_clock_at_the_exact_boundary(int secondsPastBoundary, bool allowed)
    {
        await using var s = await SeedAsync();
        s.Clock.Advance(TenUtc.AddHours(-6).AddMinutes(-2) - ClockNow(s.Factory));
        var token = await ManageTokenAsync(s, s.Reference); // fresh proof shortly before the boundary
        s.Clock.Advance(TenUtc.AddHours(-6).AddSeconds(secondsPastBoundary) - ClockNow(s.Factory));

        var lookup = (await LookupAsync(s, s.Reference, token)).Body.RootElement;
        Assert.Equal(allowed, lookup.GetProperty("canCancel").GetBoolean());
        var cancel = await CancelAsync(s, s.Reference, token);

        if (allowed)
        {
            Assert.True(cancel.Status == HttpStatusCode.OK, cancel.Text);
            await AssertRowsAsync(0, "booking.calendar_entries WHERE is_active");
        }
        else
        {
            Assert.Equal("notice", lookup.GetProperty("cancelBlockedReason").GetString());
            AssertProblem(cancel, HttpStatusCode.UnprocessableEntity, "booking.cancellation_notice_passed");
            Assert.Equal(6, cancel.Body.RootElement.GetProperty("minimumNoticeHours").GetInt32());
            await AssertUntouchedAsync(s.Reference);
        }
    }

    [Fact]
    public async Task Past_appointments_cannot_be_cancelled()
    {
        await using var s = await SeedAsync();
        s.Clock.Advance(TenUtc.AddMinutes(5) - ClockNow(s.Factory) - TimeSpan.FromSeconds(61));
        var token = await ManageTokenAsync(s, s.Reference);

        AssertProblem(await CancelAsync(s, s.Reference, token), HttpStatusCode.UnprocessableEntity, "booking.cancellation_notice_passed");
        await AssertUntouchedAsync(s.Reference);
    }

    [Fact]
    public async Task Checked_in_and_staff_cancelled_bookings_are_shown_but_not_cancellable_and_stale_versions_get_412()
    {
        await using var s = await SeedAsync();
        await ProvisionAsync(s.Factory);
        using var admin = await SignedInAsync(s.Factory);
        var token = await ManageTokenAsync(s, s.Reference);
        Assert.Equal(HttpStatusCode.OK, (await StaffAsync(admin, s.Reference, "status", new { status = "checked_in", expectedVersion = 1 })).Status);

        var lookup = (await LookupAsync(s, s.Reference, token)).Body.RootElement;
        Assert.Equal("checked_in", lookup.GetProperty("status").GetString());
        Assert.Equal("status", lookup.GetProperty("cancelBlockedReason").GetString());
        AssertProblem(await CancelAsync(s, s.Reference, token, expectedVersion: 1), HttpStatusCode.PreconditionFailed, "booking.appointment_version_mismatch");
        AssertProblem(await CancelAsync(s, s.Reference, token, expectedVersion: 2), HttpStatusCode.Conflict, "booking.patient_cancellation_not_allowed");

        Assert.Equal(HttpStatusCode.OK, (await StaffAsync(admin, s.Reference, "cancel", new { expectedVersion = 2, reason = "Staff cancelled" })).Status);
        AssertProblem(await CancelAsync(s, s.Reference, token, expectedVersion: 3), HttpStatusCode.Conflict, "booking.appointment_already_cancelled");
        await AssertRowsAsync(2, "booking.appointment_history WHERE actor = 'staff'");
        await AssertRowsAsync(0, "booking.appointment_history WHERE actor = 'patient'");
        await AssertRowsAsync(0, "booking.patient_operations");
    }

    [Fact]
    public async Task Same_key_with_a_different_request_is_a_conflict()
    {
        await using var s = await SeedAsync();
        var token = await ManageTokenAsync(s, s.Reference);
        var key = NewKey();
        Assert.Equal(HttpStatusCode.OK, (await CancelAsync(s, s.Reference, token, expectedVersion: 1, key: key)).Status);

        AssertProblem(await CancelAsync(s, s.Reference, token, expectedVersion: 2, key: key), HttpStatusCode.Conflict, "booking.idempotency_key_conflict");
        await AssertRowsAsync(1, "booking.appointment_history");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Parallel_patient_cancellations_have_exactly_one_effect(bool sameKey)
    {
        await using var s = await SeedAsync();
        var token = await ManageTokenAsync(s, s.Reference);
        var shared = NewKey();

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
        {
            var client = s.Factory.CreateClient();
            return CancelAsync(s, s.Reference, token, key: sameKey ? shared : NewKey(), client: client);
        }));

        Assert.Single(results, r => r.Status == HttpStatusCode.OK && !r.Raw.Headers.Contains("Idempotent-Replayed"));
        if (sameKey)
        {
            Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        }
        else
        {
            Assert.All(results.Where(r => r.Status != HttpStatusCode.OK), r => AssertProblem(r, HttpStatusCode.PreconditionFailed, "booking.appointment_version_mismatch"));
        }

        await AssertRowsAsync(1, "booking.appointment_history");
        await AssertRowsAsync(1, "booking.patient_operations");
        await AssertRowsAsync(1, "booking.outbox_messages WHERE type = 'booking.appointment_cancelled.v1'");
        await AssertRowsAsync(0, "booking.calendar_entries WHERE is_active");
    }

    [Fact]
    public async Task A_staff_change_racing_an_uncommitted_patient_cancellation_waits_and_then_sees_a_stale_version()
    {
        Task<AdminResponse>? staff = null;
        AdminBrowser? admin = null;
        string? reference = null;
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IPatientCancellationObserver>(
            new CallbackObserver(async () =>
            {
                staff = StaffAsync(admin!, reference!, "reschedule", new { startAtUtc = Eleven, expectedVersion = 1, reason = "Race" });
                await WaitForLockWaiterAsync(); // the staff transaction is now blocked on the appointment row
            }))));
        reference = s.Reference;
        await ProvisionAsync(s.Factory);
        admin = await SignedInAsync(s.Factory);
        var token = await ManageTokenAsync(s, s.Reference);

        var patient = await CancelAsync(s, s.Reference, token);

        Assert.True(patient.Status == HttpStatusCode.OK, patient.Text);
        var staffResult = await staff!;
        Assert.True(staffResult.Status == HttpStatusCode.PreconditionFailed && staffResult.Code == "booking.appointment_version_mismatch", staffResult.Body.RootElement.GetRawText());
        await AssertRowsAsync(1, "booking.appointment_history WHERE actor = 'patient'");
        await AssertRowsAsync(0, "booking.appointment_history WHERE actor = 'staff'");
        await AssertRowsAsync(0, "booking.calendar_entries WHERE is_active");
        admin.Dispose();
    }

    [Fact]
    public async Task A_patient_cancellation_racing_an_uncommitted_staff_change_waits_and_then_sees_a_stale_version()
    {
        Task<Response>? patient = null;
        Seeded? seeded = null;
        string? token = null;
        await using var s = seeded = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<ILifecycleAttemptObserver>(
            new LifecycleCallback(async () =>
            {
                patient = CancelAsync(seeded!, seeded!.Reference, token, client: seeded.Factory.CreateClient());
                await WaitForLockWaiterAsync();
            }))));
        await ProvisionAsync(s.Factory);
        using var admin = await SignedInAsync(s.Factory);
        token = await ManageTokenAsync(s, s.Reference);

        Assert.Equal(HttpStatusCode.OK, (await StaffAsync(admin, s.Reference, "status", new { status = "checked_in", expectedVersion = 1 })).Status);

        AssertProblem(await patient!, HttpStatusCode.PreconditionFailed, "booking.appointment_version_mismatch");
        await AssertRowsAsync(1, "booking.appointments WHERE status = 'checked_in' AND version = 2");
        await AssertRowsAsync(1, "booking.calendar_entries WHERE is_active");
        await AssertRowsAsync(0, "booking.patient_operations");
    }

    [Fact]
    public async Task A_failure_before_commit_rolls_back_status_occupancy_audit_outbox_and_idempotency()
    {
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IPatientCancellationObserver>(
            new CallbackObserver(() => throw new InvalidOperationException("forced failure")))));
        var token = await ManageTokenAsync(s, s.Reference);

        var response = await CancelAsync(s, s.Reference, token);

        Assert.Equal(HttpStatusCode.InternalServerError, response.Status);
        Assert.DoesNotContain("forced failure", response.Text, StringComparison.Ordinal);
        await AssertUntouchedAsync(s.Reference);
    }

    [Fact]
    public async Task A_database_rejected_audit_insert_rolls_the_whole_cancellation_back()
    {
        await using var s = await SeedAsync();
        var token = await ManageTokenAsync(s, s.Reference);
        // A pre-existing history row for version 2 makes the patient's audit insert violate (appointment_id, version_after).
        await ExecuteAsync(
            "INSERT INTO booking.appointment_history (id, appointment_id, operation_id, action, actor, staff_account_id, from_status, to_status, " +
            "from_start_at_utc, from_end_at_utc, to_start_at_utc, to_end_at_utc, version_after, occurred_at_utc, from_time_zone_id, to_time_zone_id) " +
            $"SELECT gen_random_uuid(), id, gen_random_uuid(), 'status_changed', 'staff', gen_random_uuid(), 'confirmed', 'confirmed', start_at_utc, end_at_utc, start_at_utc, end_at_utc, 2, now(), time_zone_id, time_zone_id FROM booking.appointments WHERE reference = '{s.Reference}'");

        var response = await CancelAsync(s, s.Reference, token);

        Assert.Equal(HttpStatusCode.InternalServerError, response.Status);
        await AssertRowsAsync(1, $"booking.appointments WHERE reference = '{s.Reference}' AND status = 'confirmed' AND version = 1");
        await AssertRowsAsync(1, "booking.calendar_entries WHERE is_active");
        await AssertRowsAsync(0, "booking.patient_operations");
        await AssertRowsAsync(0, "booking.outbox_messages WHERE type = 'booking.appointment_cancelled.v1'");
    }

    [Fact]
    public async Task A_deadlock_retries_the_whole_attempt_and_commits_once()
    {
        var attempts = 0;
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IPatientCancellationObserver>(
            new CallbackObserver(() => ++attempts == 1
                ? throw new PostgresException("forced deadlock", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected)
                : Task.CompletedTask))));
        var token = await ManageTokenAsync(s, s.Reference);

        var response = await CancelAsync(s, s.Reference, token);

        Assert.True(response.Status == HttpStatusCode.OK, response.Text);
        Assert.Equal(2, attempts);
        await AssertRowsAsync(1, "booking.appointment_history");
        await AssertRowsAsync(1, "booking.patient_operations");
        await AssertRowsAsync(1, "booking.outbox_messages WHERE type = 'booking.appointment_cancelled.v1'");
    }

    [Fact]
    public async Task Without_phone_verification_the_feature_fails_closed()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory(settings: DevSettings(("Patients:Otp:CodeLifetimeMinutes", "")));
        using var client = factory.CreateClient();

        var capabilities = await client.GetFromJsonAsync<JsonElement>("/api/booking/capabilities", Ct);
        Assert.False(capabilities.GetProperty("manageBooking").GetBoolean());
        var lookup = await SendAsync(client, "/api/manage-booking/lookup", new { reference = "DC-00000-00000", managementToken = new string('A', 43) });
        AssertProblem(lookup, HttpStatusCode.ServiceUnavailable, "booking.self_service_unavailable");
        var verify = await SendAsync(client, "/api/otp/verify-management", new { challengeId = Guid.NewGuid(), code = "123456", bookingReference = "DC-00000-00000" });
        AssertProblem(verify, HttpStatusCode.ServiceUnavailable, "otp.unavailable");
    }

    [Fact]
    public async Task Management_verification_validates_the_body_and_counts_wrong_codes_like_booking_verification()
    {
        await using var s = await SeedAsync();
        s.Clock.Advance(TimeSpan.FromSeconds(61));
        var (_, sent) = await PostAsync(s.Client, "/api/otp/send", new { phone = s.Phone });
        var challengeId = sent.RootElement.GetProperty("challengeId").GetGuid();
        var code = Inbox(s.Factory).LatestCode(s.Phone, ClockNow(s.Factory))!.Code;
        var wrong = code == "000000" ? "111111" : "000000";

        AssertProblem(await SendAsync(s.Client, "/api/otp/verify-management", new { challengeId, code }), HttpStatusCode.BadRequest, "otp.invalid_request");
        var incorrect = await SendAsync(s.Client, "/api/otp/verify-management", new { challengeId, code = wrong, bookingReference = s.Reference });
        AssertProblem(incorrect, HttpStatusCode.BadRequest, "otp.code_incorrect");
        Assert.Equal(2, incorrect.Body.RootElement.GetProperty("attemptsRemaining").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(s.Client, "/api/otp/verify-management", new { challengeId, code, bookingReference = s.Reference })).Status);
        // Consumed exactly once, for either purpose.
        AssertProblem(await SendAsync(s.Client, "/api/otp/verify-management", new { challengeId, code, bookingReference = s.Reference }), HttpStatusCode.UnprocessableEntity, "otp.challenge_unavailable");
        var (bookingVerify, _) = await PostAsync(s.Client, "/api/otp/verify", new { challengeId, code, fullName = "Someone Else" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bookingVerify);
        await AssertRowsAsync(1, $"patients.patients WHERE full_name = '{OwnerName}'");
    }

    private static Task<AdminResponse> StaffAsync(AdminBrowser admin, string reference, string action, object body) =>
        admin.SendAsync(HttpMethod.Post, $"/api/admin/appointments/{reference}/{action}", body, customize: r => r.Headers.Add("Idempotency-Key", NewKey()));

    /// <summary>Waits until another backend of this test database is blocked on a row lock.</summary>
    private async Task WaitForLockWaiterAsync()
    {
        for (var i = 0; i < 200; i++)
        {
            if (await ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0)
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        throw new TimeoutException("No transaction started waiting for the row lock.");
    }

    private async Task<object?> ScalarObjectAsync(string sql)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private sealed class CallbackObserver(Func<Task> callback) : IPatientCancellationObserver
    {
        public Task BeforeCommitAsync(int attempt, CancellationToken cancellationToken) => callback();
    }

    private sealed class LifecycleCallback(Func<Task> callback) : ILifecycleAttemptObserver
    {
        private int calls;

        public Task BeforeWriteAsync(LifecycleCommand command, int attempt, CancellationToken cancellationToken) =>
            Interlocked.Increment(ref calls) == 1 ? callback() : Task.CompletedTask;
    }
}
