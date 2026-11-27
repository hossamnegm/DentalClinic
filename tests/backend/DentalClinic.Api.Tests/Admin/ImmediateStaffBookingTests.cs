using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Features.StaffBooking;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>
/// MVP-014 (DEC-026) immediate staff booking on real PostgreSQL. "Now" is Saturday 2030-01-05 12:00 Cairo (10:00Z). The
/// doctor works Saturday 10:00–18:00 local; the service is 30 + 10 min; the persisted policy is grid 15, lead 60, 30 days.
/// Only the minimum lead time may be bypassed, only today, only for starts strictly after now, only with a reason.
/// </summary>
public sealed class ImmediateStaffBookingTests(PostgresDatabaseFixture database) : AdminTestBase(database)
{
    private const string Today = "2030-01-05";
    private const string Reason = "Walk-in patient, doctor free now";
    private const string Url = "/api/admin/appointments";

    private sealed record Seeded(ApiFactory Factory, ManualTimeProvider Clock, AdminBrowser Admin, Guid Doctor, Guid Service, CapturingLoggerProvider Logs) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private static Dictionary<string, string?> Policy(int slot = 15, int lead = 60, int days = 30, string zone = "Africa/Cairo") => DevSettings(
        ("TestPolicy:TimeZoneId", zone),
        ("TestPolicy:SlotIncrementMinutes", slot.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ("TestPolicy:MinimumLeadTimeMinutes", lead.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ("TestPolicy:MaximumDaysAhead", days.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    private async Task<Seeded> SeedAsync(
        Dictionary<string, string?>? settings = null, DateTimeOffset? now = null, int weekday = 6, string start = "10:00", string end = "18:00",
        int duration = 30, int buffer = 10, Action<IServiceCollection>? configure = null)
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(duration: duration, buffer: buffer, weekday: weekday, start: start, end: end);
        var clock = new ManualTimeProvider(now ?? Now);
        var logs = new CapturingLoggerProvider();
        var factory = DevFactory(clock: clock, settings: settings ?? Policy(), configure: services =>
        {
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logs);
            configure?.Invoke(services);
        });
        await ProvisionAsync(factory);
        return new Seeded(factory, clock, await SignedInAsync(factory), doctor, service, logs);
    }

    private static object Body(Seeded s, string start, int phone, bool? immediate = true, string? reason = Reason) =>
        new { patientName = "Immediate Patient", phone = Phone(phone), doctorId = s.Doctor, serviceId = s.Service, startAtUtc = start, immediateBooking = immediate, reason };

    private static Task<AdminResponse> BookAsync(Seeded s, object body, string? key = null) =>
        s.Admin.SendAsync(HttpMethod.Post, Url, body, customize: r => r.Headers.Add("Idempotency-Key", key ?? NewKey()));

    private static async Task<List<string>> PreviewAsync(Seeded s, Guid? service = null)
    {
        var response = await s.Admin.GetAsync($"{Url}/immediate-slots?doctorId={s.Doctor}&serviceId={service ?? s.Service}");
        Assert.True(response.Status == HttpStatusCode.OK, response.Body.RootElement.ToString());
        return [.. response.Body.RootElement.GetProperty("slots").EnumerateArray().Select(x => x.GetProperty("startAtUtc").GetString()!)];
    }

    private static async Task<List<string>> PublicSlotsAsync(Seeded s, string date = Today)
    {
        using var client = s.Factory.CreateClient();
        using var body = JsonDocument.Parse(await client.GetStringAsync($"/api/availability?doctorId={s.Doctor}&serviceId={s.Service}&date={date}", Ct));
        return [.. body.RootElement.GetProperty("slots").EnumerateArray().Select(x => x.GetProperty("startAtUtc").GetString()!)];
    }

    private async Task<string> WritesAsync()
    {
        await using var connection = await OpenConnectionAsync();
        return string.Join('|', await QueryStringsAsync(connection,
            "SELECT (SELECT count(*) FROM booking.appointments) || ',' || (SELECT count(*) FROM booking.calendar_entries) || ',' || (SELECT count(*) FROM booking.staff_bookings) || ',' || " +
            "(SELECT count(*) FROM booking.outbox_messages) || ',' || (SELECT count(*) FROM patients.patients)"));
    }

    private static void AssertProblem(AdminResponse response, HttpStatusCode status, string code)
    {
        Assert.True(response.Status == status, $"expected {(int)status} {code}, got {(int)response.Status} {response.Body.RootElement}");
        Assert.Equal(code, response.Code);
    }

    private static string Z(string local) => // Cairo is UTC+2 in January
        DateTime.ParseExact(local, "yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture).AddHours(-2).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task Inside_the_lead_time_only_the_staff_preview_offers_future_grid_slots_and_an_immediate_booking_with_a_reason_is_audited()
    {
        await using var s = await SeedAsync();

        var publicSlots = await PublicSlotsAsync(s);
        var preview = await s.Admin.GetAsync($"{Url}/immediate-slots?doctorId={s.Doctor}&serviceId={s.Service}");
        var immediate = await PreviewAsync(s);

        Assert.Equal(Z("2030-01-05 13:00"), publicSlots[0]); // the 60-minute lead still applies to everyone else
        Assert.Equal(Today, preview.Body.RootElement.GetProperty("date").GetString());
        Assert.Equal("Africa/Cairo", preview.Body.RootElement.GetProperty("timeZone").GetString());
        Assert.Equal(Now.UtcDateTime, preview.Body.RootElement.GetProperty("serverNowUtc").GetDateTime());
        AssertNoStore(preview.Raw);
        Assert.Equal(Z("2030-01-05 12:15"), immediate[0]); // strictly after 12:00: a start equal to now never qualifies
        Assert.Equal(Z("2030-01-05 17:15"), immediate[^1]); // 17:15 + 40 = 17:55; 17:30 would end 18:10
        Assert.Equal(21, immediate.Count);

        var key = NewKey();
        var booked = await BookAsync(s, Body(s, Z("2030-01-05 12:15"), 1501), key);
        var replay = await BookAsync(s, Body(s, Z("2030-01-05 12:15"), 1501), key);
        var otherReason = await BookAsync(s, Body(s, Z("2030-01-05 12:15"), 1501, reason: "Another reason"), key);
        var otherMode = await BookAsync(s, Body(s, Z("2030-01-05 12:15"), 1501, immediate: null, reason: null), key);

        Assert.True(booked.Status == HttpStatusCode.Created, booked.Body.RootElement.ToString());
        Assert.Equal("immediate", booked.Body.RootElement.GetProperty("bookingMode").GetString());
        Assert.Equal("confirmed", booked.Body.RootElement.GetProperty("status").GetString());
        Assert.DoesNotContain(Reason, booked.Body.RootElement.ToString(), StringComparison.Ordinal); // the receipt carries the mode, not the reason
        Assert.Equal(HttpStatusCode.OK, replay.Status);
        Assert.Equal(booked.Body.RootElement.GetProperty("reference").GetString(), replay.Body.RootElement.GetProperty("reference").GetString());
        AssertProblem(otherReason, HttpStatusCode.Conflict, "booking.idempotency_key_conflict");
        AssertProblem(otherMode, HttpStatusCode.Conflict, "booking.idempotency_key_conflict");
        Assert.Equal("1,1,1,1,1", await WritesAsync());
        Assert.Equal(1, await ScalarAsync(
            $"SELECT count(*) FROM booking.staff_bookings b JOIN booking.appointments a ON a.id = b.appointment_id WHERE b.booking_mode = 'immediate' AND b.immediate_reason = '{Reason}' " +
            "AND a.start_at_utc = '2030-01-05T10:15:00Z' AND a.duration_minutes = 30 AND a.buffer_minutes = 10 AND a.source = 'staff' AND b.staff_account_id = a.created_by_staff_id"));
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM booking.outbox_messages WHERE payload::text LIKE '%{Reason}%' OR payload::text LIKE '%immediate%'"));
        Assert.DoesNotContain(s.Logs.Messages, m => m.Contains(Reason, StringComparison.Ordinal) || m.Contains("Immediate Patient", StringComparison.Ordinal) || m.Contains(Phone(1501), StringComparison.Ordinal));

        var reference = booked.Body.RootElement.GetProperty("reference").GetString()!;
        var detail = await s.Admin.GetAsync($"{Url}/{reference}");
        Assert.Equal("immediate", detail.Body.RootElement.GetProperty("staffBookingMode").GetString());
        Assert.Equal(Reason, detail.Body.RootElement.GetProperty("immediateBookingReason").GetString());
        var again = await PreviewAsync(s);
        Assert.Equal(Z("2030-01-05 13:00"), again[0]); // 12:15–12:55 is occupied (duration + buffer)
    }

    [Fact]
    public async Task Normal_staff_and_public_bookings_keep_the_lead_time_and_cannot_opt_into_the_immediate_mode()
    {
        await using var s = await SeedAsync();
        var inside = Z("2030-01-05 12:15");

        AssertProblem(await BookAsync(s, Body(s, inside, 1511, immediate: null, reason: null)), HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");
        AssertProblem(await BookAsync(s, Body(s, inside, 1511, immediate: false, reason: null)), HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");
        var reasonWithoutMode = await BookAsync(s, Body(s, inside, 1511, immediate: null));
        var reasonWithFalse = await BookAsync(s, Body(s, inside, 1511, immediate: false));
        Assert.Equal("0,0,0,0,0", await WritesAsync());
        AssertProblem(reasonWithoutMode, HttpStatusCode.BadRequest, "booking.invalid_staff_booking_request");
        Assert.True(reasonWithoutMode.Body.RootElement.GetProperty("errors").TryGetProperty("reason", out _));
        AssertProblem(reasonWithFalse, HttpStatusCode.BadRequest, "booking.invalid_staff_booking_request");

        using var client = s.Factory.CreateClient();
        var token = await VerifyPhoneAsync(s.Factory, client, Phone(1512));
        var publicTry = await PostAsync(client, "/api/appointments",
            new { doctorId = s.Doctor, serviceId = s.Service, startAtUtc = inside, verificationToken = token, immediateBooking = true, reason = Reason }, NewKey());
        AssertProblem(publicTry, HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");
        Assert.DoesNotContain(inside, await PublicSlotsAsync(s));
        using (var anonymous = s.Factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = ApiFactory.BaseAddress }))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"{Url}/immediate-slots?doctorId={s.Doctor}&serviceId={s.Service}", Ct)).StatusCode);
        }

        var regular = await BookAsync(s, Body(s, Z("2030-01-05 13:00"), 1513, immediate: null, reason: null));
        Assert.True(regular.Status == HttpStatusCode.Created, regular.Body.RootElement.ToString());
        Assert.Equal("regular", regular.Body.RootElement.GetProperty("bookingMode").GetString());
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.staff_bookings WHERE booking_mode = 'regular' AND immediate_reason IS NULL"));
        var detail = await s.Admin.GetAsync($"{Url}/{regular.Body.RootElement.GetProperty("reference").GetString()}");
        Assert.Equal("regular", detail.Body.RootElement.GetProperty("staffBookingMode").GetString());
        Assert.Equal(JsonValueKind.Null, detail.Body.RootElement.GetProperty("immediateBookingReason").ValueKind);
    }

    [Theory]
    [InlineData("2030-01-05 12:00", 422, "booking.slot_not_bookable")] // exactly now
    [InlineData("2030-01-05 11:59", 422, "booking.slot_not_bookable")] // one minute in the past (and off the grid)
    [InlineData("2030-01-05 11:45", 422, "booking.slot_not_bookable")] // a past grid start
    [InlineData("2030-01-05 12:20", 422, "booking.slot_not_bookable")] // off the 15-minute grid
    [InlineData("2030-01-05 17:30", 422, "booking.slot_not_bookable")] // 30 + 10 min would end 18:10, after closing
    [InlineData("2030-01-05 18:00", 422, "booking.slot_not_bookable")] // outside the working hours
    [InlineData("2030-01-06 10:00", 422, "booking.immediate_booking_same_day_only")] // tomorrow: a normal booking
    [InlineData("2030-01-04 12:30", 422, "booking.date_in_past")]
    [InlineData("2030-01-05 17:15", 201, null)] // ends 17:55: fits completely
    public async Task An_immediate_booking_is_accepted_only_for_a_future_same_day_start_on_the_grid_inside_the_hours(string local, int status, string? code)
    {
        await using var s = await SeedAsync();

        var response = await BookAsync(s, Body(s, Z(local), 1520));

        Assert.True((int)response.Status == status, $"{local}: {(int)response.Status} {response.Body.RootElement}");
        if (code is not null)
        {
            Assert.Equal(code, response.Code);
            Assert.Equal("0,0,0,0,0", await WritesAsync()); // no patient, appointment, record or event
        }
        else
        {
            Assert.Equal("1,1,1,1,1", await WritesAsync());
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bell\u0007")]
    [InlineData("501")]
    public async Task An_immediate_booking_without_a_valid_reason_is_refused_with_400_and_writes_nothing(string? reason)
    {
        await using var s = await SeedAsync();

        var response = await BookAsync(s, Body(s, Z("2030-01-05 12:15"), 1530, reason: reason == "501" ? new string('r', 501) : reason));

        AssertProblem(response, HttpStatusCode.BadRequest, "booking.invalid_staff_booking_request");
        Assert.Equal(["reason"], response.Body.RootElement.GetProperty("errors").EnumerateObject().Select(p => p.Name));
        Assert.Equal("0,0,0,0,0", await WritesAsync());
    }

    [Fact]
    public async Task A_malformed_mode_missing_csrf_or_missing_policy_is_refused_and_writes_nothing()
    {
        await using var s = await SeedAsync();

        var malformed = await s.Admin.SendAsync(HttpMethod.Post, Url,
            new { patientName = "Immediate Patient", phone = Phone(1540), doctorId = s.Doctor, serviceId = s.Service, startAtUtc = Z("2030-01-05 12:15"), immediateBooking = "yes", reason = Reason },
            customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        var noCsrf = await s.Admin.SendAsync(HttpMethod.Post, Url, Body(s, Z("2030-01-05 12:15"), 1540), withCsrf: false,
            customize: r => r.Headers.Add("Idempotency-Key", NewKey()));

        AssertProblem(malformed, HttpStatusCode.BadRequest, "booking.invalid_staff_booking_request");
        Assert.True(malformed.Body.RootElement.GetProperty("errors").TryGetProperty("immediateBooking", out _));
        Assert.Equal(HttpStatusCode.Forbidden, noCsrf.Status);
        await ExecuteAsync("TRUNCATE booking.booking_policy_history, booking.booking_policy");
        AssertProblem(await BookAsync(s, Body(s, Z("2030-01-05 12:15"), 1540)), HttpStatusCode.ServiceUnavailable, "booking.availability_not_configured");
        AssertProblem(await s.Admin.GetAsync($"{Url}/immediate-slots?doctorId={s.Doctor}&serviceId={s.Service}"), HttpStatusCode.ServiceUnavailable, "booking.availability_not_configured");
        AssertProblem(await s.Admin.GetAsync($"{Url}/immediate-slots?doctorId=nope&serviceId={s.Service}"), HttpStatusCode.BadRequest, "booking.invalid_availability_query");
        Assert.Equal("0,0,0,0,0", await WritesAsync());
    }

    [Fact]
    public async Task Manual_blocks_closures_and_inactive_services_still_apply_to_the_preview_and_the_command()
    {
        await using var s = await SeedAsync();
        var block = await s.Admin.SendAsync(HttpMethod.Post, "/api/admin/calendar/blocks",
            new { doctorId = s.Doctor, start = $"{Today}T12:30", end = $"{Today}T13:00", reason = "Short break" }, customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        Assert.True(block.Status == HttpStatusCode.Created, block.Body.RootElement.ToString());
        var closure = await s.Admin.SendAsync(HttpMethod.Post, $"/api/admin/doctors/{s.Doctor}/closures",
            new { date = Today, start = "14:00", end = "15:00" }, customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        Assert.True(closure.Status == HttpStatusCode.Created, closure.Body.RootElement.ToString());

        var preview = await PreviewAsync(s);

        Assert.DoesNotContain(Z("2030-01-05 12:15"), preview); // 12:15–12:55 overlaps the block
        Assert.DoesNotContain(Z("2030-01-05 12:45"), preview);
        Assert.Contains(Z("2030-01-05 13:00"), preview);
        Assert.DoesNotContain(Z("2030-01-05 13:30"), preview); // 13:30–14:10 overlaps the closure
        Assert.DoesNotContain(Z("2030-01-05 14:30"), preview);
        Assert.Contains(Z("2030-01-05 15:00"), preview);
        AssertProblem(await BookAsync(s, Body(s, Z("2030-01-05 12:15"), 1550)), HttpStatusCode.Conflict, "booking.slot_unavailable");
        AssertProblem(await BookAsync(s, Body(s, Z("2030-01-05 14:00"), 1551)), HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");

        await ExecuteAsync($"UPDATE clinic.services SET is_active = false, version = version + 1 WHERE id = '{s.Service}'");
        AssertProblem(await s.Admin.GetAsync($"{Url}/immediate-slots?doctorId={s.Doctor}&serviceId={s.Service}"), HttpStatusCode.NotFound, "booking.service_not_found");
        AssertProblem(await BookAsync(s, Body(s, Z("2030-01-05 13:00"), 1552)), HttpStatusCode.NotFound, "booking.service_not_found");
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM booking.appointments"));
    }

    [Fact]
    public async Task Another_grid_another_lead_and_a_zero_day_horizon_are_honoured_and_a_day_without_hours_offers_nothing()
    {
        await using (var s = await SeedAsync(Policy(slot: 20, lead: 120, days: 0)))
        {
            var preview = await PreviewAsync(s);

            Assert.Equal(Z("2030-01-05 12:20"), preview[0]); // 20-minute grid from 10:00; strictly after 12:00
            Assert.All(preview, start => Assert.Equal(0, (DateTime.Parse(start, System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime().Minute % 20)));
            var publicSlots = await PublicSlotsAsync(s);
            Assert.DoesNotContain(publicSlots, x => string.CompareOrdinal(x, Z("2030-01-05 14:00")) < 0); // lead 120 still applies to the public
            Assert.True((await BookAsync(s, Body(s, Z("2030-01-05 12:20"), 1560))).Status == HttpStatusCode.Created);
            AssertProblem(await BookAsync(s, Body(s, Z("2030-01-05 12:30"), 1561)), HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable"); // off this grid
        }

        // Friday 2030-01-04 12:00 local: the doctor has no hours on Fridays.
        await using var friday = await SeedAsync(now: new DateTimeOffset(2030, 1, 4, 10, 0, 0, TimeSpan.Zero));
        Assert.Empty(await PreviewAsync(friday));
        AssertProblem(await BookAsync(friday, Body(friday, Z("2030-01-04 12:15"), 1562)), HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");
    }

    [Fact]
    public async Task The_immediate_preview_and_command_never_offer_a_start_whose_interval_spans_a_daylight_saving_jump()
    {
        // America/New_York springs forward on Sunday 2030-03-10 at 02:00 (EST, UTC-5) to 03:00 (EDT, UTC-4).
        // Now is 01:40 EST (06:40Z); hours 01:00–05:00; service 15 + 10 min; grid 15.
        await using var s = await SeedAsync(Policy(zone: "America/New_York"), new DateTimeOffset(2030, 3, 10, 6, 40, 0, TimeSpan.Zero),
            weekday: 0, start: "01:00", end: "05:00", duration: 15, buffer: 10);

        var preview = await PreviewAsync(s);

        Assert.Equal("2030-03-10T07:00:00Z", preview[0]); // 03:00 EDT; 01:45 EST would span the jump, 02:00–02:45 do not exist
        Assert.Equal("2030-03-10T08:30:00Z", preview[^1]); // 04:30 EDT + 25 min = 04:55
        AssertProblem(await BookAsync(s, Body(s, "2030-03-10T06:45:00Z", 1570)), HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");
        var booked = await BookAsync(s, Body(s, "2030-03-10T07:00:00Z", 1571));
        Assert.True(booked.Status == HttpStatusCode.Created, booked.Body.RootElement.ToString());
        Assert.StartsWith("2030-03-10T03:00:00-04:00", booked.Body.RootElement.GetProperty("startLocal").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Parallel_immediate_bookings_and_a_block_for_overlapping_intervals_commit_at_most_one()
    {
        await using var s = await SeedAsync();

        var results = await Task.WhenAll(
            SendRawAsync(s, HttpMethod.Post, Url, Body(s, Z("2030-01-05 12:15"), 1580), NewKey()),
            SendRawAsync(s, HttpMethod.Post, Url, Body(s, Z("2030-01-05 12:30"), 1581), NewKey()),
            SendRawAsync(s, HttpMethod.Post, "/api/admin/calendar/blocks", new { doctorId = s.Doctor, start = $"{Today}T12:15", end = $"{Today}T12:45", reason = "Break" }, NewKey()));

        Assert.Equal(1, results.Count(r => r == HttpStatusCode.Created));
        Assert.All(results.Where(r => r != HttpStatusCode.Created), r => Assert.Equal(HttpStatusCode.Conflict, r));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.calendar_entries WHERE is_active"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM booking.calendar_entries a JOIN booking.calendar_entries b ON a.id < b.id AND a.is_active AND b.is_active AND a.start_at_utc < b.end_at_utc AND b.start_at_utc < a.end_at_utc"));
    }

    [Fact]
    public async Task A_policy_edit_waits_for_an_in_flight_immediate_booking_without_lock_inversion_and_later_previews_use_the_new_grid()
    {
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var s = await SeedAsync(configure: services =>
            services.Replace(ServiceDescriptor.Singleton<IStaffBookingObserver>(new Hooks(beforeCommit: async () =>
            {
                holding.TrySetResult();
                await release.Task;
            }))));

        var booking = SendRawAsync(s, HttpMethod.Post, Url, Body(s, Z("2030-01-05 12:15"), 1590), NewKey());
        await holding.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var edit = SendRawAsync(s, HttpMethod.Put, "/api/admin/booking-settings",
            new { slotIncrementMinutes = 20, minimumLeadTimeMinutes = 60, maximumDaysAhead = 30, expectedVersion = 1 }, null);
        await WaitForAdvisoryWaiterAsync();
        Assert.False(edit.IsCompleted); // the editor waits for the in-flight booking (shared policy lock), not the reverse
        release.SetResult();

        Assert.Equal(HttpStatusCode.Created, await booking);
        Assert.Equal(HttpStatusCode.OK, await edit);
        var preview = await PreviewAsync(s);
        Assert.Equal(Z("2030-01-05 13:00"), preview[0]); // 20-minute grid; 12:20/12:40 overlap the 12:15–12:55 booking
        Assert.All(preview, start => Assert.Equal(0, DateTime.Parse(start, System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime().Minute % 20));
    }

    [Fact]
    public async Task When_the_start_becomes_now_during_the_transaction_the_command_refuses_without_a_partial_write()
    {
        ManualTimeProvider? clock = null;
        await using var s = await SeedAsync(configure: services =>
            services.Replace(ServiceDescriptor.Singleton<IStaffBookingObserver>(new Hooks(afterLocks: () =>
            {
                clock!.Advance(TimeSpan.FromMinutes(15)); // 12:15:00 exactly: the requested start is no longer strictly after now
                return Task.CompletedTask;
            }))));
        clock = s.Clock;

        var response = await BookAsync(s, Body(s, Z("2030-01-05 12:15"), 1595));

        AssertProblem(response, HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");
        Assert.Equal("0,0,0,0,0", await WritesAsync());
    }

    // ------------------------------------------------------------------ PR #31 review round 1

    private static object Named(Seeded s, string start, int phone, string name, bool? immediate, string? reason) =>
        new { patientName = name, phone = Phone(phone), doctorId = s.Doctor, serviceId = s.Service, startAtUtc = start, immediateBooking = immediate, reason };

    [Theory]
    [InlineData(900, 422)] // the clock reaches exactly 12:15:00 after the writes: start <= now, refused
    [InlineData(905, 422)] // 12:15:05: already past the start
    [InlineData(899, 201)] // 12:14:59: still strictly before the start, commits
    public async Task An_immediate_booking_whose_start_is_reached_after_validation_and_the_writes_is_rolled_back_completely(int secondsLater, int status)
    {
        ManualTimeProvider? clock = null;
        await using var s = await SeedAsync(configure: services =>
            services.Replace(ServiceDescriptor.Singleton<IStaffBookingObserver>(new Hooks(beforeCommit: () =>
            {
                clock!.Advance(TimeSpan.FromSeconds(secondsLater)); // every write is flushed; COMMIT has not run
                return Task.CompletedTask;
            }))));
        clock = s.Clock;

        var response = await BookAsync(s, Body(s, Z("2030-01-05 12:15"), 1600));

        Assert.True((int)response.Status == status, $"{secondsLater}s: {(int)response.Status} {response.Body.RootElement}");
        if (status == 422)
        {
            Assert.Equal("booking.slot_not_bookable", response.Code);
            Assert.Equal("0,0,0,0,0", await WritesAsync()); // no patient, calendar entry, appointment, staff record or outbox row survived
        }
        else
        {
            Assert.Equal("1,1,1,1,1", await WritesAsync());
        }
    }

    [Fact]
    public async Task The_commit_time_check_applies_only_to_immediate_bookings_and_normal_staff_bookings_keep_their_semantics()
    {
        ManualTimeProvider? clock = null;
        await using var s = await SeedAsync(configure: services =>
            services.Replace(ServiceDescriptor.Singleton<IStaffBookingObserver>(new Hooks(beforeCommit: () =>
            {
                clock!.Advance(TimeSpan.FromMinutes(5));
                return Task.CompletedTask;
            }))));
        clock = s.Clock;

        // 13:00 satisfies the 60-minute lead when validated at 12:00; the normal path is judged at validation, as before.
        var normal = await BookAsync(s, Body(s, Z("2030-01-05 13:00"), 1610, immediate: null, reason: null));

        Assert.True(normal.Status == HttpStatusCode.Created, normal.Body.RootElement.ToString());
        Assert.Equal("regular", normal.Body.RootElement.GetProperty("bookingMode").GetString());
    }

    [Fact]
    public async Task A_name_containing_the_old_separator_cannot_make_an_immediate_request_replay_a_regular_booking()
    {
        await using var s = await SeedAsync();
        var key = NewKey();
        var start = Z("2030-01-05 13:00"); // valid for both modes (outside the lead time)

        var regular = await BookAsync(s, Named(s, start, 1620, "Ali|immediate|walk-in", immediate: null, reason: null), key);
        var regularRetry = await BookAsync(s, Named(s, start, 1620, "Ali|immediate|walk-in", immediate: null, reason: null), key);
        var immediate = await BookAsync(s, Named(s, start, 1620, "Ali", immediate: true, reason: "walk-in"), key);

        Assert.True(regular.Status == HttpStatusCode.Created, regular.Body.RootElement.ToString());
        Assert.Equal(HttpStatusCode.OK, regularRetry.Status); // the exact retry still replays
        Assert.Equal("true", regularRetry.Raw.Headers.GetValues("Idempotent-Replayed").Single());
        AssertProblem(immediate, HttpStatusCode.Conflict, "booking.idempotency_key_conflict"); // never a replay of the other booking
        Assert.Equal("1,1,1,1,1", await WritesAsync());
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM booking.staff_bookings WHERE booking_mode = 'immediate'"));
    }

    [Fact]
    public async Task Immediate_requests_that_differ_only_in_where_a_separator_falls_or_in_a_piped_reason_are_conflicts()
    {
        await using var s = await SeedAsync();
        var key = NewKey();
        var start = Z("2030-01-05 12:15");

        var first = await BookAsync(s, Named(s, start, 1630, "Ali|immediate|walk", immediate: true, reason: "in"), key);
        var shifted = await BookAsync(s, Named(s, start, 1630, "Ali", immediate: true, reason: "walk|immediate|in"), key);
        var reasonChanged = await BookAsync(s, Named(s, start, 1630, "Ali|immediate|walk", immediate: true, reason: "in|x"), key);
        var retry = await BookAsync(s, Named(s, start, 1630, "Ali|immediate|walk", immediate: true, reason: "in"), key);

        Assert.True(first.Status == HttpStatusCode.Created, first.Body.RootElement.ToString());
        AssertProblem(shifted, HttpStatusCode.Conflict, "booking.idempotency_key_conflict");
        AssertProblem(reasonChanged, HttpStatusCode.Conflict, "booking.idempotency_key_conflict");
        Assert.Equal(HttpStatusCode.OK, retry.Status);
        Assert.Equal(first.Body.RootElement.GetProperty("reference").GetString(), retry.Body.RootElement.GetProperty("reference").GetString());
        Assert.Equal("1,1,1,1,1", await WritesAsync());
        Assert.Equal("in", await ScalarTextAsync("SELECT immediate_reason FROM booking.staff_bookings"));
    }

    [Fact]
    public void The_regular_fingerprint_is_byte_identical_to_the_historic_v1_format_and_the_immediate_one_is_a_framed_v2()
    {
        var doctor = Guid.Parse("0190a0b2-0000-7000-8000-000000000001");
        var service = Guid.Parse("0190a0b2-0000-7000-8000-000000000002");
        var start = new DateTime(2030, 1, 5, 11, 0, 0, DateTimeKind.Utc);
        var regular = new StaffBookingCommand(Guid.NewGuid(), "key-0123456789abcdef", doctor, service, start, "+15550101620", "Ali|immediate|walk-in");
        var immediate = regular with { FullName = "Ali", ImmediateReason = "walk-in" };

        var historic = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"v1|staff_booking|{doctor:D}|{service:D}|2030-01-05T11:00:00.0000000Z|+15550101620|Ali|immediate|walk-in"));
        var v2 = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"v2:staff_booking:immediate\n36:{doctor:D}\n36:{service:D}\n28:2030-01-05T11:00:00.0000000Z\n12:+15550101620\n3:Ali\n7:walk-in\n"));

        Assert.Equal(historic, StaffBookingHandler.Fingerprint(regular)); // existing records keep replaying
        Assert.Equal(v2, StaffBookingHandler.Fingerprint(immediate));
        Assert.NotEqual(StaffBookingHandler.Fingerprint(regular), StaffBookingHandler.Fingerprint(immediate)); // the reported collision
        Assert.NotEqual(
            StaffBookingHandler.Fingerprint(regular with { FullName = "Ali|immediate|walk", ImmediateReason = "in" }),
            StaffBookingHandler.Fingerprint(regular with { FullName = "Ali", ImmediateReason = "walk|immediate|in" }));
    }

    private async Task<string?> ScalarTextAsync(string sql)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = new Npgsql.NpgsqlCommand(sql, connection);
        return (await command.ExecuteScalarAsync(Ct))?.ToString();
    }

    private async Task WaitForAdvisoryWaiterAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (await ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND wait_event = 'advisory'") > 0)
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        Assert.Fail("Nothing ever waited on an advisory lock.");
    }

    private static async Task<HttpStatusCode> SendRawAsync(Seeded s, HttpMethod method, string path, object body, string? key)
    {
        using var client = s.Factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            HandleCookies = false, AllowAutoRedirect = false, BaseAddress = ApiFactory.BaseAddress,
        });
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Cookie", string.Join("; ", s.Admin.Cookies.Select(c => $"{c.Key}={c.Value}")));
        request.Headers.Add("X-CSRF-TOKEN", s.Admin.CsrfToken);
        request.Headers.Add("Origin", AdminBrowser.Origin);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        using var response = await client.SendAsync(request, Ct);
        return response.StatusCode;
    }

    private sealed class Hooks(Func<Task>? afterLocks = null, Func<Task>? beforeCommit = null) : IStaffBookingObserver
    {
        public Task AfterLocksAsync(int attempt, CancellationToken cancellationToken) => afterLocks?.Invoke() ?? Task.CompletedTask;

        public Task BeforeWriteAsync(int attempt, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task BeforeCommitAsync(int attempt, CancellationToken cancellationToken) => beforeCommit?.Invoke() ?? Task.CompletedTask;
    }
}
