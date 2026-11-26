using System.Net;
using System.Text.Json;
using DentalClinic.Api.Tests.Database;

namespace DentalClinic.Api.Tests.Booking;

/// <summary>
/// POST /api/appointments end to end: real host (Development + test transport opt-in), real PostgreSQL, frozen clock.
/// Sunday 2030-01-06 10:00 Cairo = 08:00Z. "Now" is Saturday 12:00 Cairo.
/// </summary>
public sealed class AppointmentApiTests(PostgresDatabaseFixture database) : BookingFlowTestBase(database)
{
    private const string TenLocal = "2030-01-06T08:00:00Z";
    private const string TenThirtyLocal = "2030-01-06T08:30:00Z";
    private const string ElevenLocal = "2030-01-06T09:00:00Z";

    [Fact]
    public async Task First_booking_commits_calendar_appointment_idempotency_and_outbox_together_and_returns_201()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(duration: 30, buffer: 15);
        await using var factory = DevFactory();
        using var client = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, client, Phone(100), "Receipt Patient");

        var response = await PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, token), NewKey());

        Assert.Equal(HttpStatusCode.Created, response.Status);
        var receipt = response.Body.RootElement;
        Assert.Equal(
            ["appointmentEndLocal", "doctorId", "durationMinutes", "endAtUtc", "reference", "serviceId", "startAtUtc", "startLocal", "status", "timeZone"],
            receipt.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Matches("^DC-[0-9A-HJKMNP-TV-Z]{5}-[0-9A-HJKMNP-TV-Z]{5}$", receipt.GetProperty("reference").GetString());
        Assert.Equal("confirmed", receipt.GetProperty("status").GetString());
        Assert.Equal(TenLocal, receipt.GetProperty("startAtUtc").GetString());
        Assert.Equal("2030-01-06T08:45:00Z", receipt.GetProperty("endAtUtc").GetString()); // occupied: duration + buffer
        Assert.Equal("2030-01-06T10:00:00+02:00", receipt.GetProperty("startLocal").GetString());
        Assert.Equal("2030-01-06T10:30:00+02:00", receipt.GetProperty("appointmentEndLocal").GetString()); // patient-facing end
        Assert.DoesNotContain("Receipt Patient", receipt.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(Phone(100), receipt.GetRawText(), StringComparison.Ordinal);

        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.calendar_entries WHERE kind = 'appointment' AND is_active AND start_at_utc = '" + TenLocal + "' AND end_at_utc = '2030-01-06T08:45:00Z'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.appointments a JOIN booking.calendar_entries c ON c.id = a.calendar_entry_id WHERE a.status = 'confirmed' AND a.duration_minutes = 30 AND a.buffer_minutes = 15 AND a.time_zone_id = 'Africa/Cairo'"));
        Assert.Equal(1, await CountAsync("booking.idempotency_records"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.outbox_messages WHERE status = 'pending' AND type = 'booking.appointment_confirmed.v1' AND attempts = 0"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM booking.outbox_messages WHERE payload::text LIKE '%" + Phone(100) + "%' OR payload::text LIKE '%Receipt Patient%'"));
    }

    [Fact]
    public async Task Exact_replay_returns_200_with_the_same_receipt_and_creates_nothing_new()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, client, Phone(101));
        var key = NewKey();

        var first = await PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, token), key);
        var replay = await PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, token), key);

        Assert.Equal(HttpStatusCode.Created, first.Status);
        Assert.Equal(HttpStatusCode.OK, replay.Status);
        Assert.Equal(first.Body.RootElement.GetRawText(), replay.Body.RootElement.GetRawText());
        Assert.Equal(1, await CountAsync("booking.appointments"));
        Assert.Equal(1, await CountAsync("booking.calendar_entries"));
        Assert.Equal(1, await CountAsync("booking.outbox_messages"));
    }

    [Fact]
    public async Task A_key_reused_for_another_request_or_by_another_patient_is_a_409_conflict()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, client, Phone(102));
        var otherToken = await VerifyPhoneAsync(factory, client, Phone(103));
        var key = NewKey();
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, token), key)).Status);

        AssertProblem(await PostAsync(client, "/api/appointments", Booking(doctor, service, ElevenLocal, token), key), HttpStatusCode.Conflict, "booking.idempotency_key_conflict");
        // Knowing the key is not enough to read someone's receipt: replay requires the same proof.
        var stolen = await PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, otherToken), key);
        AssertProblem(stolen, HttpStatusCode.Conflict, "booking.idempotency_key_conflict");
        Assert.False(stolen.Body.RootElement.TryGetProperty("reference", out _));
        Assert.Equal(1, await CountAsync("booking.appointments"));
    }

    [Fact]
    public async Task A_verification_proof_books_only_once_even_with_a_new_key()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, client, Phone(104));

        Assert.Equal(HttpStatusCode.Created, (await PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, token), NewKey())).Status);
        AssertProblem(await PostAsync(client, "/api/appointments", Booking(doctor, service, ElevenLocal, token), NewKey()),
            HttpStatusCode.Conflict, "booking.verification_already_used");
        Assert.Equal(1, await CountAsync("booking.calendar_entries")); // the second calendar entry was rolled back
    }

    [Fact]
    public async Task A_proof_raced_with_two_keys_for_two_slots_books_once()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, client, Phone(105));

        var results = await Task.WhenAll(
            PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, token), NewKey()),
            PostAsync(client, "/api/appointments", Booking(doctor, service, ElevenLocal, token), NewKey()));

        Assert.Equal(1, results.Count(r => r.Status == HttpStatusCode.Created));
        AssertProblem(results.Single(r => r.Status != HttpStatusCode.Created), HttpStatusCode.Conflict, "booking.verification_already_used");
        Assert.Equal(1, await CountAsync("booking.appointments"));
        Assert.Equal(1, await CountAsync("booking.calendar_entries"));
    }

    [Fact]
    public async Task Concurrent_bookings_of_one_slot_by_different_patients_produce_exactly_one_appointment()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient();
        var tokens = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            tokens.Add(await VerifyPhoneAsync(factory, client, Phone(110 + i)));
        }

        var results = await Task.WhenAll(tokens.Select(t => PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, t), NewKey())));

        Assert.Equal(1, results.Count(r => r.Status == HttpStatusCode.Created));
        Assert.All(results.Where(r => r.Status != HttpStatusCode.Created), r => AssertProblem(r, HttpStatusCode.Conflict, "booking.slot_unavailable"));
        Assert.Equal(1, await CountAsync("booking.appointments"));
        Assert.Equal(1, await CountAsync("booking.calendar_entries"));
        Assert.Equal(1, await CountAsync("booking.idempotency_records"));
        Assert.Equal(1, await CountAsync("booking.outbox_messages"));
    }

    [Fact]
    public async Task Concurrent_requests_with_one_key_commit_once_and_all_receive_the_same_receipt()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, client, Phone(120));
        var key = NewKey();

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, token), key)));

        Assert.Equal(1, results.Count(r => r.Status == HttpStatusCode.Created));
        Assert.Equal(5, results.Count(r => r.Status == HttpStatusCode.OK));
        Assert.Single(results.Select(r => r.Body.RootElement.GetProperty("reference").GetString()).Distinct());
        Assert.Equal(1, await CountAsync("booking.appointments"));
        Assert.Equal(1, await CountAsync("booking.outbox_messages"));
    }

    [Fact]
    public async Task Adjacent_slots_and_other_doctors_are_independent()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(duration: 30, buffer: 0);
        var otherDoctor = await InsertDoctorAsync("Other");
        await LinkAsync(otherDoctor, service);
        await InsertWorkingHoursAsync(otherDoctor, 0, "10:00", "12:00");
        await using var factory = DevFactory();
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Created, (await PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, await VerifyPhoneAsync(factory, client, Phone(130))), NewKey())).Status);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(client, "/api/appointments", Booking(doctor, service, TenThirtyLocal, await VerifyPhoneAsync(factory, client, Phone(131))), NewKey())).Status);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(client, "/api/appointments", Booking(otherDoctor, service, TenLocal, await VerifyPhoneAsync(factory, client, Phone(132))), NewKey())).Status);
        Assert.Equal(3, await CountAsync("booking.appointments"));
    }

    [Fact]
    public async Task Buffer_is_revalidated_so_a_too_close_next_booking_is_refused()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(duration: 30, buffer: 15);
        await using var factory = DevFactory();
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, await VerifyPhoneAsync(factory, client, Phone(140))), NewKey())).Status);

        // 10:30 would overlap the first booking's buffer (10:00–10:45).
        AssertProblem(await PostAsync(client, "/api/appointments", Booking(doctor, service, TenThirtyLocal, await VerifyPhoneAsync(factory, client, Phone(141))), NewKey()),
            HttpStatusCode.Conflict, "booking.slot_unavailable");
    }

    [Fact]
    public async Task Stale_or_changed_schedules_are_rejected_at_commit_time()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient();
        async Task<(HttpStatusCode, JsonDocument)> Book(string start, Guid? d = null, Guid? s = null) =>
            await PostAsync(client, "/api/appointments", Booking(d ?? doctor, s ?? service, start, await VerifyPhoneAsync(factory, client, Phone(150 + Interlocked.Increment(ref counter)))), NewKey());

        // Occupied by a manual block that appeared after the patient loaded availability.
        await InsertCalendarEntryAsync(doctor, Utc(TenLocal), Utc(TenThirtyLocal));
        AssertProblem(await Book(TenLocal), HttpStatusCode.Conflict, "booking.slot_unavailable");

        AssertProblem(await Book("2030-01-06T08:10:00Z"), HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");  // off the grid
        AssertProblem(await Book("2030-01-06T07:30:00Z"), HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");  // before working hours
        AssertProblem(await Book("2030-01-06T09:45:00Z"), HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");  // would end after 12:00

        await InsertClosureAsync(doctor, new DateOnly(2030, 1, 6), "11:00", "12:00");
        AssertProblem(await Book(ElevenLocal), HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");             // closure added

        AssertProblem(await Book("2030-01-04T08:00:00Z"), HttpStatusCode.UnprocessableEntity, "booking.date_in_past");
        AssertProblem(await Book("2030-01-26T08:00:00Z"), HttpStatusCode.UnprocessableEntity, "booking.date_beyond_booking_window");

        var unlinked = await InsertServiceAsync("Unlinked");
        AssertProblem(await Book(TenThirtyLocal, s: unlinked), HttpStatusCode.UnprocessableEntity, "booking.service_not_offered_by_doctor");
        await ExecuteAsync("UPDATE clinic.services SET is_active = false WHERE id = @id", ("id", service));
        AssertProblem(await Book(TenThirtyLocal), HttpStatusCode.NotFound, "booking.service_not_found");
        await ExecuteAsync("UPDATE clinic.doctors SET is_active = false WHERE id = @id", ("id", doctor));
        AssertProblem(await Book(TenThirtyLocal), HttpStatusCode.NotFound, "booking.doctor_not_found");

        Assert.Equal(0, await CountAsync("booking.appointments"));
    }

    private int counter;

    [Fact]
    public async Task Lead_time_is_revalidated_with_the_server_clock()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(weekday: 6, start: "12:00", end: "16:00"); // Saturday = today, now 12:00
        await using var factory = DevFactory(settings: DevSettings(("TestPolicy:MinimumLeadTimeMinutes", "90")));
        using var client = factory.CreateClient();

        AssertProblem(await PostAsync(client, "/api/appointments", Booking(doctor, service, "2030-01-05T11:00:00Z", await VerifyPhoneAsync(factory, client, Phone(170))), NewKey()),
            HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable"); // 13:00 is inside the 90-minute lead time
        Assert.Equal(HttpStatusCode.Created,
            (await PostAsync(client, "/api/appointments", Booking(doctor, service, "2030-01-05T11:30:00Z", await VerifyPhoneAsync(factory, client, Phone(171))), NewKey())).Status);
    }

    [Fact]
    public async Task DST_crossing_intervals_are_refused_and_a_far_away_clinic_zone_is_handled_independently_of_the_server_zone()
    {
        // Sunday 2026-03-29, Berlin: 02:00 CET jumps to 03:00 CEST at 01:00Z. A UTC start always names a real
        // instant, so the rule to prove is "the occupied interval may not span the offset change".
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(duration: 60, buffer: 0, start: "01:00", end: "05:00");
        var berlin = DevSettings(("TestPolicy:TimeZoneId", "Europe/Berlin"), ("TestPolicy:MaximumDaysAhead", "60"));
        await using (var factory = DevFactory(new ManualTimeProvider(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero)), berlin))
        {
            using var client = factory.CreateClient();

            // 01:30 CET (00:30Z) + 60 min would cross the jump: refused.
            AssertProblem(await PostAsync(client, "/api/appointments", Booking(doctor, service, "2026-03-29T00:30:00Z", await VerifyPhoneAsync(factory, client, Phone(180))), NewKey()),
                HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");

            // 01:00 CET (00:00Z) + 60 min ends exactly at the jump: allowed, shown with the CET offset.
            var created = await PostAsync(client, "/api/appointments", Booking(doctor, service, "2026-03-29T00:00:00Z", await VerifyPhoneAsync(factory, client, Phone(181))), NewKey());
            Assert.Equal(HttpStatusCode.Created, created.Status);
            Assert.Equal("2026-03-29T01:00:00+01:00", created.Body.RootElement.GetProperty("startLocal").GetString());
            Assert.Equal("2026-03-29T03:00:00+02:00", created.Body.RootElement.GetProperty("appointmentEndLocal").GetString());
            Assert.Equal("Europe/Berlin", created.Body.RootElement.GetProperty("timeZone").GetString());
        }

        // Pacific/Kiritimati is UTC+14 all year: a Sunday 10:00 local start is Saturday 20:00Z, whatever the server's zone is.
        await ArrangeEmptyDatabaseAsync();
        (doctor, service) = await SeedBookableAsync();
        var kiritimati = DevSettings(("TestPolicy:TimeZoneId", "Pacific/Kiritimati"));
        await using (var factory = DevFactory(settings: kiritimati))
        {
            using var client = factory.CreateClient();
            var created = await PostAsync(client, "/api/appointments", Booking(doctor, service, "2030-01-05T20:00:00Z", await VerifyPhoneAsync(factory, client, Phone(182))), NewKey());
            Assert.Equal(HttpStatusCode.Created, created.Status);
            Assert.Equal("2030-01-06T10:00:00+14:00", created.Body.RootElement.GetProperty("startLocal").GetString());
        }
    }

    // ---- request validation and authorization ----

    [Fact]
    public async Task Missing_or_weak_keys_bad_bodies_and_invalid_tokens_are_rejected()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, client, Phone(190));

        AssertProblem(await PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, token)), HttpStatusCode.BadRequest, "booking.idempotency_key_required");
        AssertProblem(await PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, token), "short"), HttpStatusCode.BadRequest, "booking.idempotency_key_required");
        AssertProblem(await PostAsync(client, "/api/appointments", Booking(doctor, service, "2030-01-06T10:00:00+02:00", token), NewKey()), HttpStatusCode.BadRequest, "booking.invalid_appointment_request");
        AssertProblem(await PostAsync(client, "/api/appointments", new { doctorId = doctor }, NewKey()), HttpStatusCode.BadRequest, "booking.invalid_appointment_request");
        AssertProblem(await PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, "not-a-real-token"), NewKey()), HttpStatusCode.Unauthorized, "booking.verification_required");
        AssertProblem(await PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, token[..^1] + (token[^1] == 'A' ? 'B' : 'A')), NewKey()), HttpStatusCode.Unauthorized, "booking.verification_required");
        Assert.Equal(0, await CountAsync("booking.appointments"));
    }

    [Fact]
    public async Task Expired_proofs_cannot_book()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        var clock = new ManualTimeProvider(Now);
        await using var factory = DevFactory(clock);
        using var client = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, client, Phone(191));

        clock.Advance(TimeSpan.FromMinutes(15));

        AssertProblem(await PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, token), NewKey()), HttpStatusCode.Unauthorized, "booking.verification_required");
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")] // Development without the explicit transport opt-in
    public async Task Without_providers_booking_fails_closed_and_capabilities_say_so(string environment)
    {
        var settings = DevSettings(("Notifications:DevelopmentTransport:Enabled", "false"));
        await using var factory = new ApiFactory(environment, "Host=unused", settings, new ManualTimeProvider(Now));
        using var client = factory.CreateClient();

        AssertProblem(await PostAsync(client, "/api/appointments", Booking(Guid.NewGuid(), Guid.NewGuid(), TenLocal, new string('A', 43)), NewKey()),
            HttpStatusCode.ServiceUnavailable, "booking.booking_unavailable");
        using var capabilities = JsonDocument.Parse(await client.GetStringAsync("/api/booking/capabilities", Ct));
        Assert.False(capabilities.RootElement.GetProperty("onlineBooking").GetBoolean());
        Assert.False(capabilities.RootElement.GetProperty("manageBooking").GetBoolean()); // no OTP transport: fail closed
    }

    [Fact]
    public async Task Capabilities_report_online_booking_only_when_everything_is_configured()
    {
        // MVP-012: "everything" includes a valid booking policy row in the database.
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient();

        using var capabilities = JsonDocument.Parse(await client.GetStringAsync("/api/booking/capabilities", Ct));

        Assert.True(capabilities.RootElement.GetProperty("onlineBooking").GetBoolean());
        Assert.True(capabilities.RootElement.GetProperty("manageBooking").GetBoolean());
        Assert.Equal(["onlineBooking", "manageBooking"], capabilities.RootElement.EnumerateObject().Select(p => p.Name));
    }

    // ---- atomicity ----

    [Fact]
    public async Task If_the_outbox_insert_fails_nothing_is_committed_and_the_same_key_can_succeed_later()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, client, Phone(195));
        var key = NewKey();

        await ExecuteAsync(
            "CREATE FUNCTION booking.test_fail_outbox() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected outbox failure'; END $$; " +
            "CREATE TRIGGER test_fail_outbox BEFORE INSERT ON booking.outbox_messages FOR EACH ROW EXECUTE FUNCTION booking.test_fail_outbox();");
        try
        {
            var failed = await PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, token), key);

            Assert.Equal(HttpStatusCode.InternalServerError, failed.Status);
            Assert.DoesNotContain("injected", failed.Body.RootElement.GetRawText(), StringComparison.Ordinal); // no internals leak
            Assert.Equal(0, await CountAsync("booking.calendar_entries"));
            Assert.Equal(0, await CountAsync("booking.appointments"));
            Assert.Equal(0, await CountAsync("booking.idempotency_records"));
        }
        finally
        {
            await ExecuteAsync("DROP TRIGGER test_fail_outbox ON booking.outbox_messages; DROP FUNCTION booking.test_fail_outbox();");
        }

        Assert.Equal(HttpStatusCode.Created, (await PostAsync(client, "/api/appointments", Booking(doctor, service, TenLocal, token), key)).Status);
        Assert.Equal(1, await CountAsync("booking.outbox_messages"));
    }
}
