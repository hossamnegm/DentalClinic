using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Features.StaffBooking;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>
/// MVP-010 staff booking (DEC-023) on real PostgreSQL. "Now" is Saturday 2030-01-05 12:00 Cairo (10:00Z). The doctor
/// works Sunday 10:00–13:00 local with a 30 + 15 min service on a 30-minute grid; Sunday 10:00 local is 08:00Z.
/// Phones are fictional (+1555 01xx xxxx).
/// </summary>
public sealed class StaffBookingTests(PostgresDatabaseFixture database) : AdminTestBase(database)
{
    private const string Ten = "2030-01-06T08:00:00Z";
    private const string TenThirty = "2030-01-06T08:30:00Z";
    private const string Eleven = "2030-01-06T09:00:00Z";
    private const string Noon = "2030-01-06T10:00:00Z";
    private const string Url = "/api/admin/appointments";

    private sealed record Seeded(ApiFactory Factory, AdminBrowser Admin, Guid Doctor, Guid Service, Guid StaffId, CapturingLoggerProvider Logs) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private async Task<Seeded> SeedAsync(Action<IServiceCollection>? configure = null, IReadOnlyDictionary<string, string?>? settings = null, TimeProvider? clock = null)
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(duration: 30, buffer: 15, weekday: 0, start: "10:00", end: "13:00");
        var logs = new CapturingLoggerProvider();
        var factory = DevFactory(clock: clock, settings: settings, configure: services =>
        {
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logs);
            configure?.Invoke(services);
        });
        await ProvisionAsync(factory);
        var admin = await SignedInAsync(factory);
        var staffId = (Guid)(await ScalarObjectAsync($"SELECT id FROM identity_access.staff_accounts WHERE username = '{AdminUser}'"))!;
        return new Seeded(factory, admin, doctor, service, staffId, logs);
    }

    private static object Body(Seeded s, string start, string name, string phone, Guid? doctor = null, Guid? service = null) =>
        new { patientName = name, phone, doctorId = doctor ?? s.Doctor, serviceId = service ?? s.Service, startAtUtc = start };

    private static Task<AdminResponse> BookAsync(Seeded s, string start, string name, string phone, string? key = null, Guid? service = null) =>
        s.Admin.SendAsync(HttpMethod.Post, Url, Body(s, start, name, phone, service: service), customize: r => r.Headers.Add("Idempotency-Key", key ?? NewKey()));

    private static Task<AdminResponse> BookInParallelAsync(Seeded s, object body, string key) => SendRawAsync(s, Url, body, key);

    /// <summary>A POST in the same staff session on a fresh client, sharing no mutable state (safe to run concurrently).</summary>
    private static async Task<AdminResponse> SendRawAsync(Seeded s, string path, object body, string key)
    {
        using var client = s.Factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            HandleCookies = false, AllowAutoRedirect = false, BaseAddress = ApiFactory.BaseAddress,
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Cookie", string.Join("; ", s.Admin.Cookies.Select(c => $"{c.Key}={c.Value}")));
        request.Headers.Add("X-CSRF-TOKEN", s.Admin.CsrfToken);
        request.Headers.Add("Origin", AdminBrowser.Origin);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        request.Headers.Add("Idempotency-Key", key);
        var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return new AdminResponse(response.StatusCode, JsonDocument.Parse(text.Length == 0 ? "{}" : text), response);
    }

    private static void AssertProblem(AdminResponse response, HttpStatusCode status, string code) =>
        Assert.True(response.Status == status && response.Code == code, $"expected {(int)status} {code}, got {(int)response.Status} {response.Body.RootElement}");

    private static void AssertCreated(AdminResponse response) =>
        Assert.True(response.Status == HttpStatusCode.Created, $"expected 201, got {(int)response.Status} {response.Body.RootElement}");

    private Task<long> RowsAsync(string where) => ScalarAsync("SELECT count(*) FROM " + where);

    /// <summary>Nothing of a staff booking exists: no appointment, entry, record, event or patient.</summary>
    private async Task AssertNothingWrittenAsync(long patients = 0)
    {
        Assert.Equal(0, await RowsAsync("booking.appointments WHERE source = 'staff'"));
        Assert.Equal(0, await RowsAsync("booking.staff_bookings"));
        Assert.Equal(0, await RowsAsync("booking.outbox_messages WHERE payload->>'appointmentId' IN (SELECT id::text FROM booking.appointments WHERE source = 'staff')"));
        Assert.Equal(patients, await RowsAsync("patients.patients"));
    }

    [Fact]
    public async Task A_new_phone_creates_a_staff_entered_patient_and_a_confirmed_staff_booking_with_receipt_audit_and_pending_event()
    {
        await using var s = await SeedAsync();
        var key = NewKey();

        var created = await BookAsync(s, Ten, "  New Staff Patient  ", "+1 555 010-0701", key);

        AssertCreated(created);
        var r = created.Body.RootElement;
        Assert.Equal("confirmed", r.GetProperty("status").GetString());
        Assert.Equal(1, r.GetProperty("version").GetInt32());
        Assert.Equal("New Staff Patient", r.GetProperty("patient").GetProperty("fullName").GetString());
        Assert.Equal(Phone(701), r.GetProperty("patient").GetProperty("phoneE164").GetString());
        Assert.Equal("created", r.GetProperty("patientRegistration").GetString());
        Assert.True(r.GetProperty("enteredNameMatches").GetBoolean());
        Assert.Equal("staff", r.GetProperty("source").GetString());
        Assert.Equal(s.StaffId, r.GetProperty("createdByStaffId").GetGuid());
        Assert.Equal("2030-01-06T10:00:00+02:00", r.GetProperty("startLocal").GetString());
        Assert.Equal("2030-01-06T10:30:00+02:00", r.GetProperty("appointmentEndLocal").GetString());
        Assert.Equal("2030-01-06", r.GetProperty("calendarDate").GetString());
        Assert.Equal("Africa/Cairo", r.GetProperty("timeZone").GetString());
        Assert.False(string.IsNullOrEmpty(r.GetProperty("doctor").GetProperty("name").GetString()));
        AssertNoStore(created.Raw);
        var reference = r.GetProperty("reference").GetString()!;

        // Explicit staff origin: real staff id, NO proof (none invented); staff-entered patient, not OTP-verified.
        Assert.Equal(1, await RowsAsync($"booking.appointments WHERE reference = '{reference}' AND source = 'staff' AND verification_proof_id IS NULL AND created_by_staff_id = '{s.StaffId}' AND status = 'confirmed' AND version = 1 AND duration_minutes = 30 AND buffer_minutes = 15 AND time_zone_id = 'Africa/Cairo'"));
        Assert.Equal(1, await RowsAsync($"patients.patients WHERE phone_e164 = '{Phone(701)}' AND full_name = 'New Staff Patient' AND registered_via = 'staff' AND registered_by_staff_id = '{s.StaffId}'"));
        Assert.Equal(0, await RowsAsync("patients.verification_proofs"));
        Assert.Equal(1, await RowsAsync($"booking.staff_bookings WHERE staff_account_id = '{s.StaffId}' AND patient_registration = 'created' AND octet_length(request_fingerprint) = 32"));
        Assert.Equal(1, await RowsAsync("booking.calendar_entries WHERE is_active AND kind = 'appointment'"));
        Assert.Equal(1, await RowsAsync("booking.outbox_messages WHERE type = 'booking.appointment_confirmed.v1' AND status = 'pending'"));
        Assert.Equal(0, await RowsAsync("booking.appointment_history")); // no fake lifecycle row or version
        var stored = (string)(await ScalarObjectAsync("SELECT (SELECT row_to_json(b)::text FROM booking.staff_bookings b) || (SELECT string_agg(payload::text, '') FROM booking.outbox_messages)"))!;
        Assert.DoesNotContain(Phone(701), stored, StringComparison.Ordinal);
        Assert.DoesNotContain("New Staff Patient", stored, StringComparison.Ordinal);
        Assert.DoesNotContain(key, (string)(await ScalarObjectAsync("SELECT string_agg(payload::text, '') FROM booking.outbox_messages"))!, StringComparison.Ordinal);

        // Admin list and detail show the staff origin.
        var detail = (await s.Admin.GetAsync($"{Url}/{reference}")).Body.RootElement;
        Assert.Equal("staff", detail.GetProperty("source").GetString());
        Assert.Equal(s.StaffId, detail.GetProperty("createdByStaffId").GetGuid());
        Assert.Contains("reschedule", detail.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));

        // Lost response → exact retry: the same booking, nothing written twice.
        var replay = await BookAsync(s, Ten, "New Staff Patient", Phone(701), key);
        Assert.Equal(HttpStatusCode.OK, replay.Status);
        Assert.Equal("true", replay.Raw.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(reference, replay.Body.RootElement.GetProperty("reference").GetString());
        Assert.Equal("created", replay.Body.RootElement.GetProperty("patientRegistration").GetString());
        // Same key, different request → conflict.
        AssertProblem(await BookAsync(s, Eleven, "New Staff Patient", Phone(701), key), HttpStatusCode.Conflict, "booking.idempotency_key_conflict");
        Assert.Equal(1, await RowsAsync("booking.appointments"));
        Assert.Equal(1, await RowsAsync("patients.patients"));
        Assert.Equal(1, await RowsAsync("booking.staff_bookings"));
        Assert.Equal(1, await RowsAsync("booking.outbox_messages"));

        var logs = string.Join('\n', s.Logs.Messages);
        foreach (var secret in new[] { Phone(701), "New Staff Patient", key, s.Admin.CsrfToken! })
        {
            Assert.DoesNotContain(secret, logs, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task An_existing_phone_reuses_the_patient_and_never_renames_it()
    {
        await using var s = await SeedAsync();
        using (var client = s.Factory.CreateClient())
        {
            _ = await VerifyPhoneAsync(s.Factory, client, Phone(702), "Original Online Name"); // patient created by OTP
        }

        var updatedBefore = await ScalarObjectAsync($"SELECT updated_at_utc FROM patients.patients WHERE phone_e164 = '{Phone(702)}'");

        var reused = await BookAsync(s, Ten, "Different Typed Name", Phone(702));

        AssertCreated(reused);
        var r = reused.Body.RootElement;
        Assert.Equal("reused", r.GetProperty("patientRegistration").GetString());
        Assert.Equal("Original Online Name", r.GetProperty("patient").GetProperty("fullName").GetString());
        Assert.False(r.GetProperty("enteredNameMatches").GetBoolean());
        Assert.Equal(1, await RowsAsync("patients.patients"));
        Assert.Equal(1, await RowsAsync($"patients.patients WHERE full_name = 'Original Online Name' AND registered_via = 'otp' AND registered_by_staff_id IS NULL"));
        Assert.Equal(updatedBefore, await ScalarObjectAsync($"SELECT updated_at_utc FROM patients.patients WHERE phone_e164 = '{Phone(702)}'"));
        Assert.Equal(1, await RowsAsync("booking.staff_bookings WHERE patient_registration = 'reused'"));

        var sameName = await BookAsync(s, Noon, "Original Online Name", Phone(702));
        AssertCreated(sameName);
        Assert.True(sameName.Body.RootElement.GetProperty("enteredNameMatches").GetBoolean());
        Assert.Equal(1, await RowsAsync("patients.patients"));
    }

    [Fact]
    public async Task A_staff_booking_works_with_patient_self_service_and_staff_lifecycle_and_leaves_online_bookings_intact()
    {
        await using var s = await SeedAsync();
        using var client = s.Factory.CreateClient();
        var token = await VerifyPhoneAsync(s.Factory, client, Phone(703), "Online Patient");
        var online = await PostAsync(client, "/api/appointments", Booking(s.Doctor, s.Service, Noon, token), NewKey());
        Assert.Equal(HttpStatusCode.Created, online.Status);
        var staff = await BookAsync(s, Ten, "Staff Patient", Phone(704));
        AssertCreated(staff);
        var reference = staff.Body.RootElement.GetProperty("reference").GetString()!;

        // The patient manages the staff-created booking with reference + phone + OTP (MVP-009).
        ((ManualTimeProvider)s.Factory.Services.GetRequiredService<TimeProvider>()).Advance(TimeSpan.FromSeconds(61));
        var (_, sent) = await PostAsync(client, "/api/otp/send", new { phone = Phone(704) });
        var code = Inbox(s.Factory).LatestCode(Phone(704), ClockNow(s.Factory))!.Code;
        var (_, verified) = await PostAsync(client, "/api/otp/verify-management", new { challengeId = sent.RootElement.GetProperty("challengeId").GetGuid(), code, bookingReference = reference });
        var managementToken = verified.RootElement.GetProperty("managementToken").GetString()!;
        var (lookupStatus, lookup) = await PostAsync(client, "/api/manage-booking/lookup", new { reference, managementToken });
        Assert.Equal(HttpStatusCode.OK, lookupStatus);
        Assert.True(lookup.RootElement.GetProperty("canCancel").GetBoolean());
        Assert.DoesNotContain(s.StaffId.ToString(), lookup.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("staff", lookup.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
        var (cancelStatus, _) = await PostAsync(client, "/api/manage-booking/cancel", new { reference, managementToken, expectedVersion = 1 }, NewKey());
        Assert.Equal(HttpStatusCode.OK, cancelStatus);
        Assert.Equal(1, await RowsAsync($"booking.appointments WHERE reference = '{reference}' AND status = 'cancelled' AND source = 'staff' AND created_by_staff_id = '{s.StaffId}'"));

        // Staff lifecycle commands work on staff-created bookings too.
        var second = await BookAsync(s, Ten, "Staff Patient", Phone(704)); // the slot was freed by the cancellation
        AssertCreated(second);
        var secondReference = second.Body.RootElement.GetProperty("reference").GetString()!;
        var moved = await s.Admin.SendAsync(HttpMethod.Post, $"{Url}/{secondReference}/reschedule", new { startAtUtc = Eleven, expectedVersion = 1, reason = "Moved by phone" },
            customize: m => m.Headers.Add("Idempotency-Key", NewKey()));
        Assert.Equal(HttpStatusCode.OK, moved.Status);
        Assert.Equal(1, await RowsAsync($"booking.appointments WHERE reference = '{secondReference}' AND version = 2 AND start_at_utc = '{Eleven}' AND source = 'staff'"));

        // The online booking keeps its patient origin and its (still unique) proof.
        Assert.Equal(1, await RowsAsync("booking.appointments WHERE source = 'patient' AND verification_proof_id IS NOT NULL AND created_by_staff_id IS NULL"));
        Assert.Equal(1, await RowsAsync("patients.patients WHERE registered_via = 'otp'"));
        var reuse = await PostAsync(client, "/api/appointments", Booking(s.Doctor, s.Service, Ten, token), NewKey()); // Ten is free again
        Assert.Equal(HttpStatusCode.Conflict, reuse.Status);
        Assert.Equal("booking.verification_already_used", reuse.Body.RootElement.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(null, "+15550100705", "patientName")]
    [InlineData("A", "+15550100705", "patientName")]
    [InlineData("Name\twith tab", "+15550100705", "patientName")]
    [InlineData("Valid Name", "0100 555 0705", "phone")]
    [InlineData("Valid Name", "+0155501007", "phone")]
    [InlineData("Valid Name", "+١٥٥٥٠١٠٠٧٠٥", "phone")] // Arabic-Indic digits are not stored as E.164
    [InlineData("Valid Name", null, "phone")]
    public async Task Invalid_patient_input_is_rejected_without_echoing_it_and_writes_nothing(string? name, string? phone, string field)
    {
        await using var s = await SeedAsync();

        var response = await s.Admin.SendAsync(HttpMethod.Post, Url, new { patientName = name, phone, doctorId = s.Doctor, serviceId = s.Service, startAtUtc = Ten },
            customize: r => r.Headers.Add("Idempotency-Key", NewKey()));

        AssertProblem(response, HttpStatusCode.BadRequest, "booking.invalid_staff_booking_request");
        Assert.True(response.Body.RootElement.GetProperty("errors").TryGetProperty(field, out _));
        if (phone is not null)
        {
            Assert.DoesNotContain(phone, response.Body.RootElement.GetRawText(), StringComparison.Ordinal);
        }

        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task Missing_fields_keys_and_forged_server_fields_are_handled_safely()
    {
        await using var s = await SeedAsync();

        var tooLong = await BookAsync(s, Ten, new string('x', 101), Phone(706));
        AssertProblem(tooLong, HttpStatusCode.BadRequest, "booking.invalid_staff_booking_request");
        var noTarget = await s.Admin.SendAsync(HttpMethod.Post, Url, new { patientName = "Valid Name", phone = Phone(706), startAtUtc = "2030-01-06T10:00:00+02:00" },
            customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        AssertProblem(noTarget, HttpStatusCode.BadRequest, "booking.invalid_staff_booking_request");
        Assert.Equal(["doctorId", "serviceId", "startAtUtc"], noTarget.Body.RootElement.GetProperty("errors").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        AssertProblem(await s.Admin.SendAsync(HttpMethod.Post, Url, Body(s, Ten, "Valid Name", Phone(706))), HttpStatusCode.BadRequest, "booking.idempotency_key_required");
        AssertProblem(await s.Admin.SendAsync(HttpMethod.Post, Url, Body(s, Ten, "Valid Name", Phone(706)), customize: r => r.Headers.Add("Idempotency-Key", "short")),
            HttpStatusCode.BadRequest, "booking.idempotency_key_required");
        await AssertNothingWrittenAsync();

        // EDHR-002B: patientId is a real selection field. An id no record has is refused and nothing is written.
        var unknownRecord = await s.Admin.SendAsync(HttpMethod.Post, Url,
            new { patientName = "Valid Name", phone = Phone(706), doctorId = s.Doctor, serviceId = s.Service, startAtUtc = Ten, patientId = Guid.NewGuid() },
            customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        AssertProblem(unknownRecord, HttpStatusCode.NotFound, "patients.not_found");
        await AssertNothingWrittenAsync();

        // Client-supplied staff id, status or source are ignored: the server derives them.
        var forged = await s.Admin.SendAsync(HttpMethod.Post, Url,
            new { patientName = "Valid Name", phone = Phone(706), doctorId = s.Doctor, serviceId = s.Service, startAtUtc = Ten, createdByStaffId = Guid.NewGuid(), staffAccountId = Guid.NewGuid(), status = "cancelled", source = "patient" },
            customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        AssertCreated(forged);
        Assert.Equal(1, await RowsAsync($"booking.appointments WHERE status = 'confirmed' AND source = 'staff' AND created_by_staff_id = '{s.StaffId}'"));
    }

    [Fact]
    public async Task Csrf_and_origin_protection_apply_and_anonymous_callers_get_401()
    {
        await using var s = await SeedAsync();

        AssertProblem(await s.Admin.SendAsync(HttpMethod.Post, Url, Body(s, Ten, "Valid Name", Phone(707)), withCsrf: false, customize: r => r.Headers.Add("Idempotency-Key", NewKey())),
            HttpStatusCode.Forbidden, "auth.csrf_token_invalid");
        AssertProblem(await s.Admin.SendAsync(HttpMethod.Post, Url, Body(s, Ten, "Valid Name", Phone(707)), origin: "https://evil.example", fetchSite: "cross-site", customize: r => r.Headers.Add("Idempotency-Key", NewKey())),
            HttpStatusCode.Forbidden, "auth.csrf_origin_rejected");
        using var anonymous = Browser(s.Factory);
        await anonymous.RefreshCsrfAsync();
        AssertProblem(await anonymous.SendAsync(HttpMethod.Post, Url, Body(s, Ten, "Valid Name", Phone(707)), customize: r => r.Headers.Add("Idempotency-Key", NewKey())),
            HttpStatusCode.Unauthorized, "auth.unauthenticated");
        await AssertNothingWrittenAsync();
    }

    [Theory]
    [InlineData("2030-01-06T08:10:00Z", HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable")]   // off the 30-minute grid
    [InlineData("2030-01-06T11:00:00Z", HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable")]   // 13:00 local: outside hours
    [InlineData("2030-01-06T10:30:00Z", HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable")]   // 12:30 + 30 + 15 buffer ends after 13:00
    [InlineData("2030-01-04T08:00:00Z", HttpStatusCode.UnprocessableEntity, "booking.date_in_past")]
    [InlineData("2030-01-05T09:00:00Z", HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable")]   // earlier today: already started
    [InlineData("2030-03-03T08:00:00Z", HttpStatusCode.UnprocessableEntity, "booking.date_beyond_booking_window")]
    public async Task Schedule_rules_are_revalidated_at_commit_and_a_refusal_creates_no_patient(string start, HttpStatusCode status, string code)
    {
        await using var s = await SeedAsync();

        AssertProblem(await BookAsync(s, start, "Valid Name", Phone(708)), status, code);

        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task Eligibility_closures_blocks_and_lead_time_are_enforced()
    {
        await using var s = await SeedAsync(settings: DevSettings(("TestPolicy:MinimumLeadTimeMinutes", "60")));
        var unlinked = await InsertServiceAsync("Not offered", duration: 30);
        AssertProblem(await BookAsync(s, Ten, "Valid Name", Phone(709), service: unlinked), HttpStatusCode.UnprocessableEntity, "booking.service_not_offered_by_doctor");
        AssertProblem(await s.Admin.SendAsync(HttpMethod.Post, Url, Body(s, Ten, "Valid Name", Phone(709), doctor: Guid.NewGuid()), customize: r => r.Headers.Add("Idempotency-Key", NewKey())),
            HttpStatusCode.NotFound, "booking.doctor_not_found");

        await InsertClosureAsync(s.Doctor, new DateOnly(2030, 1, 6), "12:00", "13:00");
        AssertProblem(await BookAsync(s, Noon, "Valid Name", Phone(709)), HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");

        await InsertCalendarEntryAsync(s.Doctor, Utc(Eleven), Utc("2030-01-06T09:30:00Z")); // a manual block
        AssertProblem(await BookAsync(s, Eleven, "Valid Name", Phone(709)), HttpStatusCode.Conflict, "booking.slot_unavailable");

        // Lead time: with 25 h required, Sunday 10:00 (22 h ahead) is no longer bookable.
        await using var strict = DevFactory(settings: DevSettings(("TestPolicy:MinimumLeadTimeMinutes", "1500")));
        using var strictAdmin = await SignedInAsync(strict);
        AssertProblem(await strictAdmin.SendAsync(HttpMethod.Post, Url, Body(s, Ten, "Valid Name", Phone(709)), customize: r => r.Headers.Add("Idempotency-Key", NewKey())),
            HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");
        await AssertNothingWrittenAsync();
    }

    [Theory]
    [InlineData("2030-03-30T10:00:00Z", "2030-03-31")] // Europe/Berlin spring forward: 02:00 → 03:00 local
    [InlineData("2030-10-26T10:00:00Z", "2030-10-27")] // Europe/Berlin fall back: 03:00 → 02:00 local
    public async Task Across_DST_changes_exactly_the_published_slots_are_bookable_with_their_real_local_times(string now, string date)
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(duration: 30, buffer: 0, weekday: 0, start: "01:00", end: "04:00");
        await using var factory = DevFactory(clock: new ManualTimeProvider(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture)),
            settings: DevSettings(("TestPolicy:TimeZoneId", "Europe/Berlin")));
        await ProvisionAsync(factory);
        using var admin = await SignedInAsync(factory);
        using var client = factory.CreateClient();
        var availability = await client.GetFromJsonAsync<JsonElement>($"/api/availability?doctorId={doctor}&serviceId={service}&date={date}", Ct);
        var slots = availability.GetProperty("slots").EnumerateArray().ToList();
        Assert.NotEmpty(slots);

        var phone = 710;
        foreach (var slot in slots)
        {
            var booked = await admin.SendAsync(HttpMethod.Post, Url,
                new { patientName = "DST Patient", phone = Phone(phone++), doctorId = doctor, serviceId = service, startAtUtc = slot.GetProperty("startAtUtc").GetString() },
                customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
            AssertCreated(booked);
            Assert.Equal(slot.GetProperty("startLocal").GetString(), booked.Body.RootElement.GetProperty("startLocal").GetString());
        }

        // An instant inside the working day that availability does not publish (off the local grid) is refused.
        var offGrid = DateTime.Parse(slots[0].GetProperty("startAtUtc").GetString()!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal).AddMinutes(10);
        var refused = await admin.SendAsync(HttpMethod.Post, Url,
            new { patientName = "DST Patient", phone = Phone(phone), doctorId = doctor, serviceId = service, startAtUtc = offGrid.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture) },
            customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        AssertProblem(refused, HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");
        Assert.Equal(slots.Count, await RowsAsync("booking.appointments WHERE source = 'staff'"));
    }

    [Fact]
    public async Task Staff_booking_needs_no_OTP_configuration_but_fails_closed_without_a_clinic_schedule_policy()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(duration: 30, buffer: 15, weekday: 0, start: "10:00", end: "13:00");
        await using (var noOtp = DevFactory(settings: DevSettings(("Patients:Otp:CodeLifetimeMinutes", ""), ("Notifications:DevelopmentTransport:Enabled", "false"))))
        {
            await ProvisionAsync(noOtp);
            using var admin = await SignedInAsync(noOtp);
            using var client = noOtp.CreateClient();
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await PostAsync(client, "/api/appointments", Booking(doctor, service, Ten, new string('A', 43)), NewKey())).Status);
            var staff = await admin.SendAsync(HttpMethod.Post, Url,
                new { patientName = "No Otp Patient", phone = Phone(720), doctorId = doctor, serviceId = service, startAtUtc = Ten }, customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
            AssertCreated(staff);
            Assert.Equal(1, await RowsAsync("booking.outbox_messages WHERE status = 'pending'")); // no transport: stays pending, nothing invented
        }

        await using var noPolicy = DevFactory(settings: DevSettings(("TestPolicy:TimeZoneId", "")));
        using var admin2 = await SignedInAsync(noPolicy);
        var refused = await admin2.SendAsync(HttpMethod.Post, Url,
            new { patientName = "No Policy Patient", phone = Phone(721), doctorId = doctor, serviceId = service, startAtUtc = Eleven }, customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        AssertProblem(refused, HttpStatusCode.ServiceUnavailable, "booking.availability_not_configured");
        Assert.Equal(1, await RowsAsync("patients.patients"));
        Assert.Equal(1, await RowsAsync("booking.appointments"));
    }

    [Fact]
    public async Task Parallel_requests_with_the_same_key_book_exactly_once()
    {
        await using var s = await SeedAsync();
        var key = NewKey();
        var body = Body(s, Ten, "Twin Patient", Phone(730));

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => BookInParallelAsync(s, body, key)));

        Assert.Single(results, r => r.Status == HttpStatusCode.Created);
        Assert.All(results.Where(r => r.Status != HttpStatusCode.Created), r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.Single(results.Select(r => r.Body.RootElement.GetProperty("reference").GetString()).Distinct());
        Assert.Equal(1, await RowsAsync("booking.appointments"));
        Assert.Equal(1, await RowsAsync("patients.patients"));
        Assert.Equal(1, await RowsAsync("booking.staff_bookings"));
        Assert.Equal(1, await RowsAsync("booking.outbox_messages"));
    }

    [Fact]
    public async Task Parallel_bookings_of_one_slot_with_new_phones_leave_one_booking_and_no_orphan_patient()
    {
        await using var s = await SeedAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => BookInParallelAsync(s, Body(s, Ten, "Racer " + i, Phone(740 + i)), NewKey())));

        Assert.Single(results, r => r.Status == HttpStatusCode.Created);
        Assert.All(results.Where(r => r.Status != HttpStatusCode.Created), r => AssertProblem(r, HttpStatusCode.Conflict, "booking.slot_unavailable"));
        Assert.Equal(1, await RowsAsync("booking.calendar_entries WHERE is_active"));
        Assert.Equal(1, await RowsAsync("patients.patients")); // the losers' new patients rolled back with their bookings
        Assert.Equal(1, await RowsAsync("booking.staff_bookings"));
        Assert.Equal(1, await RowsAsync("booking.outbox_messages"));
    }

    [Fact]
    public async Task Simultaneous_bookings_for_one_new_phone_create_a_single_patient()
    {
        await using var s = await SeedAsync();

        var results = await Task.WhenAll(new[] { Ten, Eleven, Noon }.Select(start => BookInParallelAsync(s, Body(s, start, "Shared Phone Patient", Phone(750)), NewKey())));

        Assert.All(results, AssertCreated);
        Assert.Equal(1, await RowsAsync("patients.patients"));
        Assert.Equal(1, await RowsAsync("booking.staff_bookings WHERE patient_registration = 'created'"));
        Assert.Equal(2, await RowsAsync("booking.staff_bookings WHERE patient_registration = 'reused'"));
        Assert.Single(results.Select(r => r.Body.RootElement.GetProperty("patient").GetProperty("id").GetGuid()).Distinct());
        // Adjacent and different-doctor bookings still coexist.
        var other = await InsertDoctorAsync("Second Doctor");
        await LinkAsync(other, s.Service);
        await InsertWorkingHoursAsync(other, 0, "10:00", "13:00");
        var parallelDoctor = await s.Admin.SendAsync(HttpMethod.Post, Url, Body(s, Ten, "Other Doctor Patient", Phone(751), doctor: other), customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        AssertCreated(parallelDoctor);
        AssertProblem(await BookAsync(s, TenThirty, "Overlap Patient", Phone(752)), HttpStatusCode.Conflict, "booking.slot_unavailable"); // 10:30 overlaps 10:00 + buffer
    }

    [Fact]
    public async Task A_public_booking_racing_an_uncommitted_staff_booking_waits_and_loses_and_vice_versa_no_patient_is_left_behind()
    {
        Task<(HttpStatusCode Status, JsonDocument Body)>? online = null;
        Seeded? seeded = null;
        string? token = null;
        await using var s = seeded = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IStaffBookingObserver>(new Hooks(beforeCommit: async () =>
        {
            var client = seeded!.Factory.CreateClient();
            online = PostAsync(client, "/api/appointments", Booking(seeded.Doctor, seeded.Service, Ten, token!), NewKey());
            await WaitForLockWaiterAsync(); // the public insert waits on the uncommitted staff calendar entry
        }, once: true))));
        using (var c = s.Factory.CreateClient())
        {
            token = await VerifyPhoneAsync(s.Factory, c, Phone(760), "Online Racer");
        }

        AssertCreated(await BookAsync(s, Ten, "Staff Racer", Phone(761)));
        var lost = await online!;
        Assert.Equal(HttpStatusCode.Conflict, lost.Status);
        Assert.Equal("booking.slot_unavailable", lost.Body.RootElement.GetProperty("code").GetString());

        // Reverse: the public booking already holds Noon; a staff booking with a NEW phone loses and creates no patient.
        using var client2 = s.Factory.CreateClient();
        ((ManualTimeProvider)s.Factory.Services.GetRequiredService<TimeProvider>()).Advance(TimeSpan.FromSeconds(61));
        var token2 = await VerifyPhoneAsync(s.Factory, client2, Phone(760), "Online Racer");
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(client2, "/api/appointments", Booking(s.Doctor, s.Service, Noon, token2), NewKey())).Status);
        AssertProblem(await BookAsync(s, Noon, "Never Saved", Phone(762)), HttpStatusCode.Conflict, "booking.slot_unavailable");
        Assert.Equal(0, await RowsAsync($"patients.patients WHERE phone_e164 = '{Phone(762)}'"));
        Assert.Equal(2, await RowsAsync("booking.calendar_entries WHERE is_active"));
    }

    [Fact]
    public async Task A_manual_block_committed_after_validation_wins_and_the_new_patient_is_rolled_back()
    {
        Seeded? seeded = null;
        await using var s = seeded = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IStaffBookingObserver>(new Hooks(beforeWrite: async () =>
        {
            var block = await SendRawAsync(seeded!, "/api/admin/calendar/blocks",
                new { doctorId = seeded!.Doctor, start = "2030-01-06T10:00", end = "2030-01-06T10:30", reason = "Fictional block" }, NewKey());
            Assert.Equal(HttpStatusCode.Created, block.Status);
        }, once: true))));

        AssertProblem(await BookAsync(s, Ten, "Block Loser", Phone(770)), HttpStatusCode.Conflict, "booking.slot_unavailable");

        await AssertNothingWrittenAsync();
        Assert.Equal(1, await RowsAsync("booking.calendar_entries WHERE is_active AND kind = 'block'"));
    }

    [Fact]
    public async Task A_closure_saved_while_a_staff_booking_holds_the_schedule_lock_waits_and_then_sees_the_booking()
    {
        Task<AdminResponse>? closure = null;
        Seeded? seeded = null;
        await using var s = seeded = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IStaffBookingObserver>(new Hooks(beforeCommit: async () =>
        {
            closure = SendRawAsync(seeded!, $"/api/admin/doctors/{seeded!.Doctor}/closures", new { date = "2030-01-06" }, NewKey());
            await WaitForLockWaiterAsync(); // the Clinic writer waits for the exclusive schedule lock
        }, once: true))));

        AssertCreated(await BookAsync(s, Ten, "Locked Patient", Phone(771)));

        AssertProblem(await closure!, HttpStatusCode.Conflict, "clinic.change_affects_bookings");
        Assert.Equal(0, await RowsAsync("clinic.doctor_schedule_exceptions"));
    }

    [Fact]
    public async Task A_schedule_change_committed_before_validation_is_respected()
    {
        Seeded? seeded = null;
        await using var s = seeded = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IStaffBookingObserver>(new Hooks(afterLocks: async () =>
            await InsertClosureAsync(seeded!.Doctor, new DateOnly(2030, 1, 6)), once: true))));

        AssertProblem(await BookAsync(s, Ten, "Closed Day Patient", Phone(772)), HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");

        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task An_OTP_verification_of_the_same_phone_waits_for_the_staff_booking_and_one_patient_remains()
    {
        Task<(HttpStatusCode Status, JsonDocument Body)>? verify = null;
        Seeded? seeded = null;
        Guid challenge = default;
        string? code = null;
        await using var s = seeded = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IStaffBookingObserver>(new Hooks(beforeCommit: async () =>
        {
            var client = seeded!.Factory.CreateClient();
            verify = PostAsync(client, "/api/otp/verify", new { challengeId = challenge, code, fullName = "Name From Otp" });
            await WaitForLockWaiterAsync(); // the OTP upsert waits on the uncommitted staff-entered patient
        }, once: true))));
        using (var client = s.Factory.CreateClient())
        {
            var (_, sent) = await PostAsync(client, "/api/otp/send", new { phone = Phone(773) });
            challenge = sent.RootElement.GetProperty("challengeId").GetGuid();
            code = Inbox(s.Factory).LatestCode(Phone(773), ClockNow(s.Factory))!.Code;
        }

        var booked = await BookAsync(s, Ten, "Name From Staff", Phone(773));

        AssertCreated(booked);
        Assert.Equal("created", booked.Body.RootElement.GetProperty("patientRegistration").GetString());
        Assert.Equal(HttpStatusCode.OK, (await verify!).Status);
        Assert.Equal(1, await RowsAsync("patients.patients"));
        var patientId = booked.Body.RootElement.GetProperty("patient").GetProperty("id").GetGuid();
        Assert.Equal(1, await RowsAsync($"patients.verification_proofs WHERE patient_id = '{patientId}'")); // the OTP proof names the same patient
        Assert.Equal(1, await RowsAsync($"patients.patients WHERE id = '{patientId}' AND registered_via = 'staff'")); // provenance stays
    }

    [Fact]
    public async Task A_failure_before_commit_rolls_back_the_patient_entry_appointment_audit_and_event()
    {
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IStaffBookingObserver>(new Hooks(
            beforeCommit: () => throw new InvalidOperationException("forced failure")))));

        var response = await BookAsync(s, Ten, "Rolled Back Patient", Phone(780));

        Assert.Equal(HttpStatusCode.InternalServerError, response.Status);
        Assert.DoesNotContain("forced failure", response.Body.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(Phone(780), response.Body.RootElement.GetRawText(), StringComparison.Ordinal);
        await AssertNothingWrittenAsync();
        Assert.Equal(0, await RowsAsync("booking.calendar_entries"));
        Assert.Equal(0, await RowsAsync("booking.outbox_messages"));
    }

    [Fact]
    public async Task A_deadlock_retries_the_whole_attempt_and_commits_exactly_once()
    {
        var attempts = 0;
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IStaffBookingObserver>(new Hooks(
            beforeWrite: () => ++attempts == 1 ? throw new PostgresException("forced deadlock", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected) : Task.CompletedTask))));

        AssertCreated(await BookAsync(s, Ten, "Retry Patient", Phone(781)));

        Assert.Equal(2, attempts);
        Assert.Equal(1, await RowsAsync("patients.patients"));
        Assert.Equal(1, await RowsAsync("booking.appointments"));
        Assert.Equal(1, await RowsAsync("booking.staff_bookings WHERE patient_registration = 'created'"));
        Assert.Equal(1, await RowsAsync("booking.outbox_messages"));
    }

    [Fact]
    public async Task The_database_enforces_origin_integrity_immutability_and_an_append_only_audit()
    {
        await using var s = await SeedAsync();
        AssertCreated(await BookAsync(s, Ten, "Integrity Patient", Phone(790)));
        await using var connection = await OpenConnectionAsync();

        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, null!, () => ExecuteAsync(connection, "UPDATE booking.appointments SET created_by_staff_id = gen_random_uuid()"));
        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, null!, () => ExecuteAsync(connection, "UPDATE booking.appointments SET source = 'patient', verification_proof_id = gen_random_uuid(), created_by_staff_id = NULL"));
        var rewrite = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "UPDATE booking.staff_bookings SET patient_registration = 'reused'"));
        Assert.Equal(PostgresErrorCodes.RestrictViolation, rewrite.SqlState);
        var delete = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "DELETE FROM booking.staff_bookings"));
        Assert.Equal(PostgresErrorCodes.RestrictViolation, delete.SqlState);

        // A staff appointment without its record cannot commit; a record must match its appointment.
        var entry = await InsertCalendarEntryAsync(s.Doctor, Utc(Noon), Utc("2030-01-06T10:45:00Z"), "appointment", connection: connection);
        var orphan = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection,
            "INSERT INTO booking.appointments (id, reference, patient_id, verification_proof_id, doctor_id, service_id, calendar_entry_id, status, start_at_utc, end_at_utc, duration_minutes, buffer_minutes, time_zone_id, created_at_utc, updated_at_utc, version, source, created_by_staff_id) " +
            $"VALUES (gen_random_uuid(), 'DC-AAAAA-ZZZZZ', gen_random_uuid(), NULL, '{s.Doctor}', '{s.Service}', '{entry}', 'confirmed', '{Noon}', '2030-01-06T10:45:00Z', 30, 15, 'Africa/Cairo', now(), now(), 1, 'staff', '{s.StaffId}')"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, orphan.SqlState);
        var mismatch = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection,
            "INSERT INTO booking.staff_bookings SELECT gen_random_uuid(), id, gen_random_uuid(), 'other-key-0123456789', decode(repeat('00', 32), 'hex'), patient_id, 'created', now() FROM booking.appointments"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, mismatch.SqlState);
        // Neither a proof AND a staff id, nor neither.
        await AssertRejectedAsync(PostgresErrorCodes.CheckViolation, "ck_appointments_source", () => ExecuteAsync(connection,
            "INSERT INTO booking.appointments (id, reference, patient_id, verification_proof_id, doctor_id, service_id, calendar_entry_id, status, start_at_utc, end_at_utc, duration_minutes, buffer_minutes, time_zone_id, created_at_utc, updated_at_utc, version, source) " +
            $"VALUES (gen_random_uuid(), 'DC-AAAAA-YYYYY', gen_random_uuid(), NULL, '{s.Doctor}', '{s.Service}', '{entry}', 'confirmed', '{Noon}', '2030-01-06T10:45:00Z', 30, 15, 'Africa/Cairo', now(), now(), 1, 'patient')"));
        Assert.Equal(1, await RowsAsync("booking.staff_bookings"));
    }

    /// <summary>Waits until another backend of this test database is blocked on a lock.</summary>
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

        throw new TimeoutException("No transaction started waiting for a lock.");
    }

    private async Task<object?> ScalarObjectAsync(string sql)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }

    private sealed class Hooks(Func<Task>? afterLocks = null, Func<Task>? beforeWrite = null, Func<Task>? beforeCommit = null, bool once = false) : IStaffBookingObserver
    {
        private int calls;

        public Task AfterLocksAsync(int attempt, CancellationToken cancellationToken) => Run(afterLocks);

        public Task BeforeWriteAsync(int attempt, CancellationToken cancellationToken) => Run(beforeWrite);

        public Task BeforeCommitAsync(int attempt, CancellationToken cancellationToken) => Run(beforeCommit);

        private Task Run(Func<Task>? hook)
        {
            if (hook is null)
            {
                return Task.CompletedTask;
            }

            return once && Interlocked.Increment(ref calls) > 1 ? Task.CompletedTask : hook();
        }
    }
}
