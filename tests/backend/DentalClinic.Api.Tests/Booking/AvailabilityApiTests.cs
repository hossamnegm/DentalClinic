using System.Net;
using System.Text.Json;
using DentalClinic.Api.Tests.Database;

namespace DentalClinic.Api.Tests.Booking;

/// <summary>
/// GET /api/availability end to end: real host, real PostgreSQL, explicit policy settings and a frozen clock.
/// Error responses are pinned as (HTTP status, ProblemDetails code) pairs (DEC-013).
/// </summary>
public sealed class AvailabilityApiTests(PostgresDatabaseFixture database) : DatabaseTestBase(database)
{
    // Sunday 2030-01-06, Cairo (UTC+02:00 in January). "Now" is Saturday 2030-01-05 12:00 local.
    private const string Sunday = "2030-01-06";
    private static readonly DateTimeOffset Now = new(2030, 1, 5, 10, 0, 0, TimeSpan.Zero);

    private static readonly Dictionary<string, string?> CairoPolicy = new()
    {
        ["TestPolicy:TimeZoneId"] = "Africa/Cairo",
        ["TestPolicy:SlotIncrementMinutes"] = "30",
        ["TestPolicy:MinimumLeadTimeMinutes"] = "0",
        ["TestPolicy:MaximumDaysAhead"] = "14",
    };

    [Fact]
    public async Task Returns_sorted_utc_slots_with_local_display_values_and_the_booking_window()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedAsync(duration: 30, buffer: 15, ("10:00", "12:00"), ("17:00", "18:00"));

        using var response = await GetAsync(doctor, service, Sunday);
        using var body = await ReadJsonAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var root = body.RootElement;
        Assert.Equal(["bookingWindow", "date", "doctorId", "serviceId", "slots", "timeZone"], PropertyNames(root));
        Assert.Equal(doctor, root.GetProperty("doctorId").GetGuid());
        Assert.Equal(service, root.GetProperty("serviceId").GetGuid());
        Assert.Equal(Sunday, root.GetProperty("date").GetString());
        Assert.Equal("Africa/Cairo", root.GetProperty("timeZone").GetString());
        Assert.Equal("2030-01-05", root.GetProperty("bookingWindow").GetProperty("firstDate").GetString());
        Assert.Equal("2030-01-19", root.GetProperty("bookingWindow").GetProperty("lastDate").GetString());

        var slots = root.GetProperty("slots").EnumerateArray().ToList();
        // 45-minute occupation on a 30-minute grid: 10:00, 10:30, 11:00 (11:30 would end 12:15); 17:00 (17:30 ends 18:15).
        Assert.Equal(["2030-01-06T08:00:00Z", "2030-01-06T08:30:00Z", "2030-01-06T09:00:00Z", "2030-01-06T15:00:00Z"],
            slots.Select(s => s.GetProperty("startAtUtc").GetString()));
        Assert.Equal("2030-01-06T08:45:00Z", slots[0].GetProperty("endAtUtc").GetString());
        Assert.Equal("2030-01-06T10:00:00+02:00", slots[0].GetProperty("startLocal").GetString());
        Assert.Equal("2030-01-06T10:45:00+02:00", slots[0].GetProperty("endLocal").GetString());
        Assert.All(slots, s => Assert.Equal(["endAtUtc", "endLocal", "startAtUtc", "startLocal"], PropertyNames(s)));
    }

    [Fact]
    public async Task Active_calendar_entries_of_the_doctor_remove_slots_and_inactive_or_other_doctors_entries_do_not()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedAsync(duration: 30, buffer: 0, ("10:00", "12:00"));
        var otherDoctor = await InsertDoctorAsync("Other");
        await InsertCalendarEntryAsync(doctor, Utc("2030-01-06T08:30:00Z"), Utc("2030-01-06T09:00:00Z"), kind: "appointment"); // 10:30–11:00
        await InsertCalendarEntryAsync(doctor, Utc("2030-01-06T09:30:00Z"), Utc("2030-01-06T09:45:00Z"), kind: "block");       // 11:30–11:45
        await InsertCalendarEntryAsync(doctor, Utc("2030-01-06T08:00:00Z"), Utc("2030-01-06T08:30:00Z"), isActive: false);     // released
        await InsertCalendarEntryAsync(otherDoctor, Utc("2030-01-06T09:00:00Z"), Utc("2030-01-06T09:30:00Z"));                 // other doctor

        Assert.Equal(["10:00", "11:00"], await LocalStartsAsync(doctor, service, Sunday));
    }

    [Fact]
    public async Task Closed_day_returns_200_with_no_slots_and_partial_closures_are_subtracted()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedAsync(duration: 30, buffer: 0, ("10:00", "12:00"));
        await InsertClosureAsync(doctor, DateOnly.Parse(Sunday), "10:30", "11:30");

        Assert.Equal(["10:00", "11:30"], await LocalStartsAsync(doctor, service, Sunday));

        await InsertClosureAsync(doctor, DateOnly.Parse(Sunday));
        Assert.Empty(await LocalStartsAsync(doctor, service, Sunday));
    }

    [Fact]
    public async Task Today_excludes_past_starts_using_the_clinic_clock()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedAsync(duration: 30, buffer: 0, ("09:00", "14:00"), weekday: 6); // Saturday = "today"

        // Now = 12:00 Cairo: 12:00 itself is still offered, earlier starts are not.
        Assert.Equal(["12:00", "12:30", "13:00", "13:30"], await LocalStartsAsync(doctor, service, "2030-01-05"));
    }

    [Fact]
    public async Task Daylight_saving_gap_is_handled_end_to_end()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedAsync(duration: 60, buffer: 0, ("01:00", "05:00"));
        var berlin = new Dictionary<string, string?>(CairoPolicy) { ["TestPolicy:TimeZoneId"] = "Europe/Berlin", ["TestPolicy:MaximumDaysAhead"] = "60" };

        // Sunday 2026-03-29 in Berlin: 02:00–02:59 do not exist. 01:00 CET + 60 min ends exactly at the jump (allowed);
        // 01:30 CET + 60 min would cross it (skipped); 02:00/02:30 do not exist; 03:00, 03:30, 04:00 CEST follow.
        using var response = await GetAsync(doctor, service, "2026-03-29", berlin, new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero));
        using var body = await ReadJsonAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Europe/Berlin", body.RootElement.GetProperty("timeZone").GetString());
        Assert.Equal(
            ["2026-03-29T01:00:00+01:00", "2026-03-29T03:00:00+02:00", "2026-03-29T03:30:00+02:00", "2026-03-29T04:00:00+02:00"],
            body.RootElement.GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("startLocal").GetString()));
        Assert.Equal(
            ["2026-03-29T00:00:00Z", "2026-03-29T01:00:00Z", "2026-03-29T01:30:00Z", "2026-03-29T02:00:00Z"],
            body.RootElement.GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("startAtUtc").GetString()));
        Assert.Equal("2026-03-29T03:00:00+02:00", body.RootElement.GetProperty("slots")[0].GetProperty("endLocal").GetString());
    }

    // ---- validation and errors: (status, code) pairs ----

    [Theory]
    [InlineData("")]
    [InlineData("?serviceId=00000000-0000-7000-8000-000000000001&date=2030-01-06")]
    [InlineData("?doctorId=not-a-guid&serviceId=00000000-0000-7000-8000-000000000001&date=2030-01-06")]
    [InlineData("?doctorId=00000000-0000-0000-0000-000000000000&serviceId=00000000-0000-7000-8000-000000000001&date=2030-01-06")]
    [InlineData("?doctorId=00000000-0000-7000-8000-000000000001&serviceId=00000000-0000-7000-8000-000000000001&date=06-01-2030")]
    [InlineData("?doctorId=00000000-0000-7000-8000-000000000001&serviceId=00000000-0000-7000-8000-000000000001&date=2030-02-30")]
    [InlineData("?doctorId=00000000-0000-7000-8000-000000000001&serviceId=00000000-0000-7000-8000-000000000001&date=2030-01-06T00:00")]
    public async Task Malformed_queries_return_400_with_field_errors(string query)
    {
        await using var factory = new ApiFactory("Production", "Host=unused", CairoPolicy, new FixedTimeProvider(Now));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/availability" + query, Ct);
        using var body = await ReadJsonAsync(response);

        AssertProblem(response, body, HttpStatusCode.BadRequest, "booking.invalid_availability_query");
        Assert.NotEmpty(body.RootElement.GetProperty("errors").EnumerateObject());
    }

    [Theory]
    [InlineData("missing-row")]
    [InlineData("invalid-zone")]
    [InlineData("unreachable-database")]
    public async Task A_missing_or_invalid_policy_row_or_an_unreachable_database_fails_closed_with_503_and_no_slots(string scenario)
    {
        // MVP-012: the policy is the database row; there is no configuration fallback to guess from.
        if (scenario != "unreachable-database")
        {
            await ArrangeEmptyDatabaseAsync();
            ApiFactory.ReplacePolicy(Database.ConnectionString, scenario == "missing-row" ? "" : "Mars/Olympus_Mons", 30, 0, 14);
        }

        await using var factory = new ApiFactory(
            "Production", scenario == "unreachable-database" ? "Host=127.0.0.1;Port=1;Database=x;Username=u;Password=p;Timeout=2" : Database.ConnectionString,
            settings: null, new FixedTimeProvider(Now));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/api/availability?doctorId={Guid.CreateVersion7()}&serviceId={Guid.CreateVersion7()}&date={Sunday}", Ct);
        using var body = await ReadJsonAsync(response);

        AssertProblem(response, body, HttpStatusCode.ServiceUnavailable, "booking.availability_not_configured");
        Assert.False(body.RootElement.TryGetProperty("slots", out _));
        Assert.DoesNotContain("time_zone", body.RootElement.GetRawText(), StringComparison.Ordinal); // details stay in logs
        Assert.DoesNotContain("Mars", body.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2030-01-04", "booking.date_in_past")]               // yesterday in Cairo
    [InlineData("2030-01-20", "booking.date_beyond_booking_window")] // today + 15 days
    public async Task Dates_outside_the_booking_window_return_422_with_the_window(string date, string code)
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedAsync(duration: 30, buffer: 0, ("10:00", "12:00"));

        using var response = await GetAsync(doctor, service, date);
        using var body = await ReadJsonAsync(response);

        AssertProblem(response, body, HttpStatusCode.UnprocessableEntity, code);
        Assert.Equal("2030-01-05", body.RootElement.GetProperty("bookingWindow").GetProperty("firstDate").GetString());
        Assert.Equal("2030-01-19", body.RootElement.GetProperty("bookingWindow").GetProperty("lastDate").GetString());
    }

    [Fact]
    public async Task Last_day_of_the_window_is_accepted()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedAsync(duration: 30, buffer: 0, ("10:00", "11:00"));

        using var response = await GetAsync(doctor, service, "2030-01-19");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Unknown_inactive_and_ineligible_doctor_service_combinations_return_stable_codes()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedAsync(duration: 30, buffer: 0, ("10:00", "12:00"));
        var inactiveDoctor = await InsertDoctorAsync("Inactive", isActive: false);
        var inactiveService = await InsertServiceAsync("Retired", isActive: false);
        var notOffered = await InsertServiceAsync("Not offered");
        await LinkAsync(inactiveDoctor, service);
        await LinkAsync(doctor, inactiveService);

        await AssertProblemAsync(Guid.CreateVersion7(), service, HttpStatusCode.NotFound, "booking.doctor_not_found");
        await AssertProblemAsync(inactiveDoctor, service, HttpStatusCode.NotFound, "booking.doctor_not_found");
        await AssertProblemAsync(doctor, Guid.CreateVersion7(), HttpStatusCode.NotFound, "booking.service_not_found");
        await AssertProblemAsync(doctor, inactiveService, HttpStatusCode.NotFound, "booking.service_not_found");
        await AssertProblemAsync(doctor, notOffered, HttpStatusCode.UnprocessableEntity, "booking.service_not_offered_by_doctor");

        async Task AssertProblemAsync(Guid d, Guid s, HttpStatusCode status, string code)
        {
            using var response = await GetAsync(d, s, Sunday);
            using var body = await ReadJsonAsync(response);
            AssertProblem(response, body, status, code);
        }
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task Write_methods_are_not_allowed(string method)
    {
        await using var factory = new ApiFactory("Production", "Host=unused", CairoPolicy, new FixedTimeProvider(Now));
        using var client = factory.CreateClient();

        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/api/availability"), Ct);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    // ---- helpers ----

    private async Task<(Guid Doctor, Guid Service)> SeedAsync(int duration, int buffer, (string Start, string End) first, params (string Start, string End)[] more) =>
        await SeedAsync(duration, buffer, [first, .. more], weekday: 0);

    private async Task<(Guid Doctor, Guid Service)> SeedAsync(int duration, int buffer, (string Start, string End) window, int weekday) =>
        await SeedAsync(duration, buffer, [window], weekday);

    private async Task<(Guid Doctor, Guid Service)> SeedAsync(int duration, int buffer, (string Start, string End)[] windows, int weekday)
    {
        var doctor = await InsertDoctorAsync();
        var service = await InsertServiceAsync(duration: duration, buffer: buffer);
        await LinkAsync(doctor, service);
        foreach (var (start, end) in windows)
        {
            await InsertWorkingHoursAsync(doctor, weekday, start, end);
        }

        return (doctor, service);
    }

    private async Task<HttpResponseMessage> GetAsync(
        Guid doctor, Guid service, string date, IReadOnlyDictionary<string, string?>? policy = null, DateTimeOffset? now = null)
    {
        await using var factory = new ApiFactory("Production", Database.ConnectionString, policy ?? CairoPolicy, new FixedTimeProvider(now ?? Now));
        using var client = factory.CreateClient();
        var response = await client.GetAsync($"/api/availability?doctorId={doctor}&serviceId={service}&date={date}", Ct);
        await response.Content.LoadIntoBufferAsync(Ct);
        return response;
    }

    private async Task<List<string>> LocalStartsAsync(Guid doctor, Guid service, string date)
    {
        using var response = await GetAsync(doctor, service, date);
        using var body = await ReadJsonAsync(response);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return [.. body.RootElement.GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("startLocal").GetString()![11..16])];
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));

    private static void AssertProblem(HttpResponseMessage response, JsonDocument body, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(code, body.RootElement.GetProperty("code").GetString());
        Assert.Equal((int)status, body.RootElement.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("title").GetString()));
    }

    private static List<string> PropertyNames(JsonElement element) =>
        [.. element.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)];
}
