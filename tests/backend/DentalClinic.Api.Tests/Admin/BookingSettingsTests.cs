using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Features.AdminBookingSettings;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>
/// MVP-012 admin booking settings (DEC-024) on real PostgreSQL: baseline, persistence across hosts, the admin API
/// contract and its security, versioning, audit, and that every booking consumer follows the persisted policy.
/// "Now" is Saturday 2030-01-05 12:00 Cairo (10:00Z); Sunday 10:00 Cairo is 08:00Z (UTC+2 in January).
/// </summary>
public sealed class BookingSettingsTests(PostgresDatabaseFixture database) : AdminTestBase(database)
{
    internal const string Url = "/api/admin/booking-settings";

    private sealed record Seeded(ApiFactory Factory, AdminBrowser Admin, Guid Doctor, Guid Service, Guid StaffId) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            await Factory.DisposeAsync();
        }
    }

    /// <summary>Development host on the shared database; <paramref name="policy"/> null keeps the migration baseline row.</summary>
    private async Task<Seeded> SeedAsync(
        (int Slot, int Lead, int Days)? policy = null, Action<IServiceCollection>? configure = null, int weekday = 0, string start = "10:00", string end = "12:00")
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(duration: 30, buffer: 0, weekday: weekday, start: start, end: end);
        var factory = DevFactory(settings: Settings(policy), configure: configure);
        await ProvisionAsync(factory);
        var admin = await SignedInAsync(factory);
        var staffId = Guid.Parse((await QueryAsync($"SELECT id::text FROM identity_access.staff_accounts WHERE username = '{AdminUser}'")).Single());
        return new Seeded(factory, admin, doctor, service, staffId);
    }

    /// <summary>Development settings; without a policy the TestPolicy seam is left out so the baseline row stays.</summary>
    internal static Dictionary<string, string?> Settings((int Slot, int Lead, int Days)? policy)
    {
        var settings = DevSettings();
        foreach (var key in settings.Keys.Where(k => k.StartsWith(ApiFactory.TestPolicyPrefix, StringComparison.Ordinal)).ToList())
        {
            settings.Remove(key);
        }

        if (policy is { } p)
        {
            settings["TestPolicy:TimeZoneId"] = "Africa/Cairo";
            settings["TestPolicy:SlotIncrementMinutes"] = p.Slot.ToString(System.Globalization.CultureInfo.InvariantCulture);
            settings["TestPolicy:MinimumLeadTimeMinutes"] = p.Lead.ToString(System.Globalization.CultureInfo.InvariantCulture);
            settings["TestPolicy:MaximumDaysAhead"] = p.Days.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return settings;
    }

    internal static Task<AdminResponse> PutAsync(AdminBrowser admin, int slot, int lead, int days, int version) =>
        admin.SendAsync(HttpMethod.Put, Url, new { slotIncrementMinutes = slot, minimumLeadTimeMinutes = lead, maximumDaysAhead = days, expectedVersion = version });

    private static Task<AdminResponse> RawPutAsync(AdminBrowser admin, string body, string contentType = "application/json") =>
        admin.SendAsync(HttpMethod.Put, Url, customize: r => r.Content = new StringContent(body, Encoding.UTF8, contentType));

    private static async Task<(HttpStatusCode Status, string? Code, List<string> Starts, string? LastDate)> AvailabilityAsync(ApiFactory factory, Seeded s, string date)
    {
        using var client = factory.CreateClient();
        using var response = await client.GetAsync($"/api/availability?doctorId={s.Doctor}&serviceId={s.Service}&date={date}", Ct);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var root = body.RootElement;
        return response.StatusCode == HttpStatusCode.OK
            ? (response.StatusCode, null, [.. root.GetProperty("slots").EnumerateArray().Select(x => x.GetProperty("startAtUtc").GetString()!)],
                root.GetProperty("bookingWindow").GetProperty("lastDate").GetString())
            : (response.StatusCode, root.GetProperty("code").GetString(), [], null);
    }

    private static Task<AdminResponse> StaffBookAsync(Seeded s, string startUtc, int phone) =>
        s.Admin.SendAsync(HttpMethod.Post, "/api/admin/appointments",
            new { patientName = "Settings Patient " + phone, phone = Phone(phone), doctorId = s.Doctor, serviceId = s.Service, startAtUtc = startUtc },
            customize: r => r.Headers.Add("Idempotency-Key", NewKey()));

    private async Task<(HttpStatusCode Status, string? Code)> PatientBookAsync(Seeded s, string startUtc, int phone)
    {
        using var client = s.Factory.CreateClient();
        var token = await VerifyPhoneAsync(s.Factory, client, Phone(phone));
        var response = await PostAsync(client, "/api/appointments", Booking(s.Doctor, s.Service, startUtc, token), NewKey());
        return (response.Status, response.Body.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null);
    }

    private static Task<AdminResponse> RescheduleAsync(Seeded s, string reference, string startUtc, int version) =>
        s.Admin.SendAsync(HttpMethod.Post, $"/api/admin/appointments/{reference}/reschedule",
            new { startAtUtc = startUtc, expectedVersion = version, reason = "Settings test" }, customize: r => r.Headers.Add("Idempotency-Key", NewKey()));

    private static void AssertProblem(AdminResponse response, HttpStatusCode status, string code) =>
        Assert.True(response.Status == status && response.Code == code, $"expected {(int)status} {code}, got {(int)response.Status} {response.Body.RootElement}");

    private static void AssertSaved(AdminResponse response, bool changed, int version)
    {
        Assert.True(response.Status == HttpStatusCode.OK, $"expected 200, got {(int)response.Status} {response.Body.RootElement}");
        Assert.Equal(changed, response.Body.RootElement.GetProperty("changed").GetBoolean());
        Assert.Equal(version, response.Body.RootElement.GetProperty("settings").GetProperty("version").GetInt32());
    }

    private async Task<List<string>> QueryAsync(string sql)
    {
        await using var connection = await OpenConnectionAsync();
        return await QueryStringsAsync(connection, sql);
    }

    private Task<List<string>> PolicyRowAsync() => QueryAsync(
        "SELECT time_zone_id || '|' || slot_increment_minutes || '|' || minimum_lead_time_minutes || '|' || maximum_days_ahead || '|' || version || '|' || coalesce(updated_by_staff_id::text, '-') FROM booking.booking_policy");

    // ------------------------------------------------------------------ baseline, persistence, instances

    [Fact]
    public async Task Initial_settings_are_the_approved_baseline_and_a_save_persists_across_restarts_and_every_instance_sharing_the_database()
    {
        await using var s = await SeedAsync();
        await using var otherInstance = DevFactory(settings: Settings(null)); // a second app instance, same database
        using var other = await SignedInAsync(otherInstance);

        var initial = await s.Admin.GetAsync(Url);
        Assert.Equal(HttpStatusCode.OK, initial.Status);
        AssertNoStore(initial.Raw);
        var root = initial.Body.RootElement;
        Assert.Equal(["limits", "maximumDaysAhead", "minimumLeadTimeMinutes", "slotIncrementMinutes", "timeZoneId", "updatedAtUtc", "updatedByStaffId", "version"],
            root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("Africa/Cairo", root.GetProperty("timeZoneId").GetString());
        Assert.Equal(15, root.GetProperty("slotIncrementMinutes").GetInt32());
        Assert.Equal(60, root.GetProperty("minimumLeadTimeMinutes").GetInt32());
        Assert.Equal(30, root.GetProperty("maximumDaysAhead").GetInt32());
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("updatedByStaffId").ValueKind);
        Assert.Equal("""{"slotIncrementMinutes":{"min":5,"max":240},"minimumLeadTimeMinutes":{"min":0,"max":10080},"maximumDaysAhead":{"min":0,"max":90}}""",
            root.GetProperty("limits").GetRawText());
        Assert.Equal(15, (await other.GetAsync(Url)).Body.RootElement.GetProperty("slotIncrementMinutes").GetInt32()); // warm the other instance

        var saved = await PutAsync(s.Admin, 20, 90, 45, 1);

        AssertSaved(saved, changed: true, version: 2);
        AssertNoStore(saved.Raw);
        Assert.Equal(s.StaffId, saved.Body.RootElement.GetProperty("settings").GetProperty("updatedByStaffId").GetGuid());
        Assert.Equal([$"Africa/Cairo|20|90|45|2|{s.StaffId}"], await PolicyRowAsync());
        // The other instance (already warm) sees it at once: no per-instance cache. So does its public availability.
        var seen = (await other.GetAsync(Url)).Body.RootElement;
        Assert.Equal((20, 90, 45, 2), (seen.GetProperty("slotIncrementMinutes").GetInt32(), seen.GetProperty("minimumLeadTimeMinutes").GetInt32(),
            seen.GetProperty("maximumDaysAhead").GetInt32(), seen.GetProperty("version").GetInt32()));
        Assert.Equal("2030-02-19", (await AvailabilityAsync(otherInstance, s, "2030-01-06")).LastDate); // today + 45 days

        // A restarted process (a brand-new host) reads the same row.
        await using var restarted = DevFactory(settings: Settings(null));
        using var again = await SignedInAsync(restarted);
        Assert.Equal(2, (await again.GetAsync(Url)).Body.RootElement.GetProperty("version").GetInt32());
    }

    // ------------------------------------------------------------------ security

    [Fact]
    public async Task Anonymous_tokenless_cross_site_and_role_less_callers_can_neither_read_nor_change_the_policy()
    {
        await using var s = await SeedAsync(configure: services =>
        {
            services.AddHttpContextAccessor();
            services.AddSingleton<IClaimsTransformation, DropRoleOnHeader>();
        });
        using var anonymous = Browser(s.Factory);
        await anonymous.RefreshCsrfAsync();
        var body = new { slotIncrementMinutes = 20, minimumLeadTimeMinutes = 90, maximumDaysAhead = 45, expectedVersion = 1 };

        AssertProblem(await anonymous.GetAsync(Url), HttpStatusCode.Unauthorized, "auth.unauthenticated");
        AssertProblem(await anonymous.SendAsync(HttpMethod.Put, Url, body), HttpStatusCode.Unauthorized, "auth.unauthenticated");
        AssertProblem(await s.Admin.SendAsync(HttpMethod.Put, Url, body, withCsrf: false), HttpStatusCode.Forbidden, "auth.csrf_token_invalid");
        AssertProblem(await s.Admin.SendAsync(HttpMethod.Put, Url, body, origin: "https://evil.example", fetchSite: "cross-site"),
            HttpStatusCode.Forbidden, "auth.csrf_origin_rejected");
        AssertProblem(await s.Admin.SendAsync(HttpMethod.Get, Url, customize: DropRoleOnHeader.Mark), HttpStatusCode.Forbidden, "auth.forbidden");
        AssertProblem(await s.Admin.SendAsync(HttpMethod.Put, Url, body, customize: DropRoleOnHeader.Mark), HttpStatusCode.Forbidden, "auth.forbidden");

        Assert.Equal(["Africa/Cairo|15|60|30|1|-"], await PolicyRowAsync());
        Assert.Equal(0, await CountAsync("booking.booking_policy_history"));
        AssertSaved(await PutAsync(s.Admin, 20, 90, 45, 1), changed: true, version: 2); // the same session, properly, works
    }

    [Theory]
    [InlineData("""{"slotIncrementMinutes":20,"minimumLeadTimeMinutes":90,"maximumDaysAhead":45}""", "expectedVersion")]
    [InlineData("""{"minimumLeadTimeMinutes":90,"maximumDaysAhead":45,"expectedVersion":1}""", "slotIncrementMinutes")]
    [InlineData("""{"slotIncrementMinutes":20,"minimumLeadTimeMinutes":90,"maximumDaysAhead":45,"expectedVersion":1,"timeZoneId":"Asia/Riyadh"}""", "timeZoneId")]
    [InlineData("""{"slotIncrementMinutes":20,"minimumLeadTimeMinutes":90,"maximumDaysAhead":45,"expectedVersion":1,"updatedByStaffId":"00000000-0000-7000-8000-000000000001"}""", "updatedByStaffId")]
    [InlineData("""{"SlotIncrementMinutes":20,"minimumLeadTimeMinutes":90,"maximumDaysAhead":45,"expectedVersion":1}""", "SlotIncrementMinutes")]
    [InlineData("""{"slotIncrementMinutes":"20","minimumLeadTimeMinutes":90,"maximumDaysAhead":45,"expectedVersion":1}""", "slotIncrementMinutes")]
    [InlineData("""{"slotIncrementMinutes":20.5,"minimumLeadTimeMinutes":90,"maximumDaysAhead":45,"expectedVersion":1}""", "slotIncrementMinutes")]
    [InlineData("""{"slotIncrementMinutes":null,"minimumLeadTimeMinutes":90,"maximumDaysAhead":45,"expectedVersion":1}""", "slotIncrementMinutes")]
    [InlineData("""{"slotIncrementMinutes":4,"minimumLeadTimeMinutes":90,"maximumDaysAhead":45,"expectedVersion":1}""", "slotIncrementMinutes")]
    [InlineData("""{"slotIncrementMinutes":241,"minimumLeadTimeMinutes":90,"maximumDaysAhead":45,"expectedVersion":1}""", "slotIncrementMinutes")]
    [InlineData("""{"slotIncrementMinutes":20,"minimumLeadTimeMinutes":-1,"maximumDaysAhead":45,"expectedVersion":1}""", "minimumLeadTimeMinutes")]
    [InlineData("""{"slotIncrementMinutes":20,"minimumLeadTimeMinutes":10081,"maximumDaysAhead":45,"expectedVersion":1}""", "minimumLeadTimeMinutes")]
    [InlineData("""{"slotIncrementMinutes":20,"minimumLeadTimeMinutes":90,"maximumDaysAhead":-1,"expectedVersion":1}""", "maximumDaysAhead")]
    [InlineData("""{"slotIncrementMinutes":20,"minimumLeadTimeMinutes":90,"maximumDaysAhead":91,"expectedVersion":1}""", "maximumDaysAhead")]
    [InlineData("""{"slotIncrementMinutes":20,"minimumLeadTimeMinutes":90,"maximumDaysAhead":45,"expectedVersion":0}""", "expectedVersion")]
    [InlineData("""{"slotIncrementMinutes":20,"slotIncrementMinutes":25,"minimumLeadTimeMinutes":90,"maximumDaysAhead":45,"expectedVersion":1}""", "slotIncrementMinutes")]
    [InlineData("""[20,90,45,1]""", "body")]
    [InlineData("""{"slotIncrementMinutes":20,""", "body")]
    [InlineData("", "body")]
    public async Task Invalid_bodies_are_rejected_with_a_stable_code_naming_the_field_and_change_nothing(string json, string field)
    {
        await using var s = await SeedAsync();

        var response = await RawPutAsync(s.Admin, json);

        AssertProblem(response, HttpStatusCode.BadRequest, BookingSettingsEndpoints.InvalidCode);
        Assert.True(response.Body.RootElement.GetProperty("errors").TryGetProperty(field, out _), response.Body.RootElement.GetRawText());
        Assert.DoesNotContain("Asia/Riyadh", response.Body.RootElement.GetRawText(), StringComparison.Ordinal); // values are not echoed
        Assert.Equal(["Africa/Cairo|15|60|30|1|-"], await PolicyRowAsync());
        Assert.Equal(0, await CountAsync("booking.booking_policy_history"));
    }

    [Fact]
    public async Task Non_json_and_oversized_bodies_are_rejected_without_a_write()
    {
        await using var s = await SeedAsync();
        var valid = """{"slotIncrementMinutes":20,"minimumLeadTimeMinutes":90,"maximumDaysAhead":45,"expectedVersion":1}""";

        AssertProblem(await RawPutAsync(s.Admin, valid, "text/plain"), HttpStatusCode.BadRequest, BookingSettingsEndpoints.InvalidCode);
        AssertProblem(await RawPutAsync(s.Admin, valid.Replace("}", "," + new string(' ', 1100) + "}", StringComparison.Ordinal)),
            HttpStatusCode.RequestEntityTooLarge, BookingSettingsEndpoints.InvalidCode);
        Assert.Equal(["Africa/Cairo|15|60|30|1|-"], await PolicyRowAsync());
    }

    // ------------------------------------------------------------------ versions, no-op, audit

    [Fact]
    public async Task A_stale_version_gets_412_and_never_overwrites_the_other_admins_change_and_an_identical_save_writes_nothing()
    {
        await using var s = await SeedAsync();
        await ProvisionAsync(s.Factory, "second.admin");
        using var second = await SignedInAsync(s.Factory, "second.admin");

        AssertSaved(await PutAsync(s.Admin, 20, 90, 45, 1), changed: true, version: 2);
        AssertProblem(await PutAsync(second, 30, 0, 10, 1), HttpStatusCode.PreconditionFailed, BookingSettingsEndpoints.VersionMismatchCode);
        AssertProblem(await PutAsync(second, 20, 90, 45, 1), HttpStatusCode.PreconditionFailed, BookingSettingsEndpoints.VersionMismatchCode); // stale even if identical
        Assert.Equal([$"Africa/Cairo|20|90|45|2|{s.StaffId}"], await PolicyRowAsync());

        // An identical save with the current version is a no-op: same version, no audit entry, same metadata.
        var before = await QueryAsync("SELECT updated_at_utc::text FROM booking.booking_policy");
        var same = await PutAsync(second, 20, 90, 45, 2);
        AssertSaved(same, changed: false, version: 2);
        Assert.Equal(s.StaffId, same.Body.RootElement.GetProperty("settings").GetProperty("updatedByStaffId").GetGuid());
        Assert.Equal(before, await QueryAsync("SELECT updated_at_utc::text FROM booking.booking_policy"));
        Assert.Equal(1, await CountAsync("booking.booking_policy_history"));
    }

    [Fact]
    public async Task Each_committed_edit_appends_one_immutable_audit_entry_with_the_server_derived_actor_and_old_and_new_values()
    {
        await using var s = await SeedAsync();

        AssertSaved(await PutAsync(s.Admin, 20, 90, 45, 1), changed: true, version: 2);
        AssertSaved(await PutAsync(s.Admin, 20, 0, 45, 2), changed: true, version: 3);

        Assert.Equal(
            [$"1|2|{s.StaffId}|Africa/Cairo|15|20|60|90|30|45", $"2|3|{s.StaffId}|Africa/Cairo|20|20|90|0|45|45"],
            await QueryAsync(
                "SELECT from_version || '|' || to_version || '|' || changed_by_staff_id || '|' || time_zone_id || '|' || from_slot_increment_minutes || '|' || to_slot_increment_minutes || '|' || " +
                "from_minimum_lead_time_minutes || '|' || to_minimum_lead_time_minutes || '|' || from_maximum_days_ahead || '|' || to_maximum_days_ahead FROM booking.booking_policy_history ORDER BY to_version"));
        Assert.Equal(["changed_at_utc", "changed_by_staff_id", "from_maximum_days_ahead", "from_minimum_lead_time_minutes", "from_slot_increment_minutes", "from_version", "id",
                "time_zone_id", "to_maximum_days_ahead", "to_minimum_lead_time_minutes", "to_slot_increment_minutes", "to_version"],
            await QueryAsync("SELECT column_name FROM information_schema.columns WHERE table_schema = 'booking' AND table_name = 'booking_policy_history' ORDER BY column_name"));
        await using var connection = await OpenConnectionAsync();
        Assert.Equal(PostgresErrorCodes.RestrictViolation,
            (await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "UPDATE booking.booking_policy_history SET to_slot_increment_minutes = 5"))).SqlState);
        Assert.Equal(PostgresErrorCodes.RestrictViolation,
            (await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "DELETE FROM booking.booking_policy_history"))).SqlState);
    }

    // ------------------------------------------------------------------ fail closed

    [Theory]
    [InlineData("")]                  // row missing
    [InlineData("Mars/Olympus_Mons")] // row present but its zone is unknown
    public async Task A_missing_or_invalid_policy_row_fails_every_consumer_closed_with_stable_codes(string zone)
    {
        await using var s = await SeedAsync(policy: (15, 0, 14));
        var booked = await StaffBookAsync(s, "2030-01-06T08:00:00Z", 1);
        Assert.Equal(HttpStatusCode.Created, booked.Status);
        var reference = booked.Body.RootElement.GetProperty("reference").GetString()!;
        SetPolicy(zone, 15, 0, 14);

        AssertProblem(await s.Admin.GetAsync(Url), HttpStatusCode.ServiceUnavailable, BookingSettingsEndpoints.UnavailableCode);
        AssertProblem(await PutAsync(s.Admin, 20, 0, 14, 1), HttpStatusCode.ServiceUnavailable, BookingSettingsEndpoints.UnavailableCode);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "booking.availability_not_configured"),
            (await AvailabilityAsync(s.Factory, s, "2030-01-06")) is var a ? (a.Status, a.Code) : default);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "booking.booking_unavailable"), await PatientBookAsync(s, "2030-01-06T09:00:00Z", 2));
        AssertProblem(await StaffBookAsync(s, "2030-01-06T09:00:00Z", 3), HttpStatusCode.ServiceUnavailable, "booking.availability_not_configured");
        AssertProblem(await s.Admin.GetAsync($"/api/admin/appointments/{reference}/reschedule-options?date=2030-01-06"),
            HttpStatusCode.ServiceUnavailable, "booking.availability_not_configured");
        AssertProblem(await RescheduleAsync(s, reference, "2030-01-06T09:00:00Z", 1), HttpStatusCode.ServiceUnavailable, "booking.availability_not_configured");
        AssertProblem(await s.Admin.GetAsync("/api/admin/appointments?from=2030-01-06&to=2030-01-06"), HttpStatusCode.ServiceUnavailable, "admin.clinic_timezone_not_configured");
        AssertProblem(await s.Admin.GetAsync("/api/admin/calendar/blocks?from=2030-01-06&to=2030-01-06"), HttpStatusCode.ServiceUnavailable, "admin.clinic_timezone_not_configured");
        using var client = s.Factory.CreateClient();
        Assert.False((await client.GetFromJsonAsync<JsonElement>("/api/booking/capabilities", Ct)).GetProperty("onlineBooking").GetBoolean());
        Assert.Equal(["confirmed|2030-01-06 08:00:00+00"], await QueryAsync("SELECT status || '|' || (start_at_utc AT TIME ZONE 'UTC')::text || '+00' FROM booking.appointments"));
    }

    [Fact]
    public async Task Capabilities_need_otp_a_transport_and_a_valid_policy_row_and_never_crash_when_the_database_is_unreachable()
    {
        await ArrangeEmptyDatabaseAsync();
        async Task<bool> OnlineAsync(ApiFactory factory)
        {
            using var client = factory.CreateClient();
            using var response = await client.GetAsync("/api/booking/capabilities", Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("onlineBooking").GetBoolean();
        }

        await using (var ready = DevFactory(settings: Settings(null)))
        {
            Assert.True(await OnlineAsync(ready));
            SetPolicy("");
            Assert.False(await OnlineAsync(ready)); // same process, row gone: fails closed immediately
        }

        await using (var noOtp = new ApiFactory("Production", Database.ConnectionString))
        {
            SetPolicy("Africa/Cairo", 15, 60, 30);
            Assert.False(await OnlineAsync(noOtp)); // valid policy, no OTP/transport
        }

        await using var unreachable = new ApiFactory("Development", "Host=127.0.0.1;Port=1;Database=x;Username=u;Password=p;Timeout=2", Settings(null));
        Assert.False(await OnlineAsync(unreachable));
    }

    [Fact]
    public async Task Leftover_Booking_Availability_configuration_refuses_startup_with_the_operator_message()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = new ApiFactory("Production", Database.ConnectionString,
            new Dictionary<string, string?> { ["Booking:Availability:SlotIncrementMinutes"] = "20" });

        var refused = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        var validation = Assert.IsType<OptionsValidationException>(refused.GetBaseException() as OptionsValidationException ?? refused);
        Assert.Contains("superseded by the database booking policy", validation.Message, StringComparison.Ordinal);
        Assert.Contains("Still set: Booking:Availability:SlotIncrementMinutes.", validation.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("20", validation.Message.Replace("2026", "", StringComparison.Ordinal), StringComparison.Ordinal); // the value is not echoed
        Assert.Equal(["Africa/Cairo|15|60|30|1|-"], await PolicyRowAsync()); // the config value was not applied anywhere
    }

    // ------------------------------------------------------------------ every consumer follows the persisted policy

    [Fact]
    public async Task Changing_the_grid_changes_availability_and_both_booking_commits_consistently()
    {
        await using var s = await SeedAsync(policy: (15, 0, 14));
        Assert.Equal(["2030-01-06T08:00:00Z", "2030-01-06T08:15:00Z", "2030-01-06T08:30:00Z", "2030-01-06T08:45:00Z", "2030-01-06T09:00:00Z", "2030-01-06T09:15:00Z", "2030-01-06T09:30:00Z"],
            (await AvailabilityAsync(s.Factory, s, "2030-01-06")).Starts);

        AssertSaved(await PutAsync(s.Admin, 30, 0, 14, 1), changed: true, version: 2); // loosen → tighten: 15 → 30

        Assert.Equal(["2030-01-06T08:00:00Z", "2030-01-06T08:30:00Z", "2030-01-06T09:00:00Z", "2030-01-06T09:30:00Z"], (await AvailabilityAsync(s.Factory, s, "2030-01-06")).Starts);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable"), await PatientBookAsync(s, "2030-01-06T08:15:00Z", 1));
        AssertProblem(await StaffBookAsync(s, "2030-01-06T08:45:00Z", 2), HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");
        Assert.Equal(HttpStatusCode.Created, (await StaffBookAsync(s, "2030-01-06T08:30:00Z", 3)).Status);

        AssertSaved(await PutAsync(s.Admin, 15, 0, 14, 2), changed: true, version: 3); // back to 15: the booked 08:30–09:00 stays occupied
        Assert.Equal(["2030-01-06T08:00:00Z", "2030-01-06T09:00:00Z", "2030-01-06T09:15:00Z", "2030-01-06T09:30:00Z"], (await AvailabilityAsync(s.Factory, s, "2030-01-06")).Starts);
        Assert.Equal((HttpStatusCode.Created, null), await PatientBookAsync(s, "2030-01-06T09:15:00Z", 4));
    }

    [Fact]
    public async Task Changing_the_lead_time_moves_the_earliest_start_for_availability_patient_and_staff_booking_at_the_exact_boundary()
    {
        // Saturday (today) 12:00–16:00 Cairo = 10:00Z–14:00Z; now is 10:00Z; 30-minute grid.
        await using var s = await SeedAsync(policy: (30, 60, 14), weekday: 6, start: "12:00", end: "16:00");
        Assert.Equal("2030-01-05T11:00:00Z", (await AvailabilityAsync(s.Factory, s, "2030-01-05")).Starts[0]); // now + 60 exactly
        AssertProblem(await StaffBookAsync(s, "2030-01-05T10:30:00Z", 1), HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");
        Assert.Equal(HttpStatusCode.Created, (await StaffBookAsync(s, "2030-01-05T11:00:00Z", 2)).Status);

        AssertSaved(await PutAsync(s.Admin, 30, 120, 14, 1), changed: true, version: 2); // tighten

        Assert.Equal("2030-01-05T12:00:00Z", (await AvailabilityAsync(s.Factory, s, "2030-01-05")).Starts[0]);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable"), await PatientBookAsync(s, "2030-01-05T11:30:00Z", 3));
        Assert.Equal((HttpStatusCode.Created, null), await PatientBookAsync(s, "2030-01-05T12:00:00Z", 4));

        AssertSaved(await PutAsync(s.Admin, 30, 0, 14, 2), changed: true, version: 3); // loosen to 0: "now" itself is bookable
        Assert.Equal(["2030-01-05T10:00:00Z", "2030-01-05T10:30:00Z", "2030-01-05T11:30:00Z"], (await AvailabilityAsync(s.Factory, s, "2030-01-05")).Starts.Take(3));
        Assert.Equal(HttpStatusCode.Created, (await StaffBookAsync(s, "2030-01-05T10:30:00Z", 5)).Status);
    }

    [Fact]
    public async Task Changing_the_horizon_moves_the_inclusive_last_day_for_availability_booking_reschedule_options_and_reschedule()
    {
        await using var s = await SeedAsync(policy: (30, 0, 1)); // today Sat Jan 5 → last day Sun Jan 6
        await InsertWorkingHoursAsync(s.Doctor, 1, "10:00", "12:00"); // Monday Jan 7 too
        var booked = await StaffBookAsync(s, "2030-01-06T08:00:00Z", 1); // the last day itself is bookable
        Assert.Equal(HttpStatusCode.Created, booked.Status);
        var reference = booked.Body.RootElement.GetProperty("reference").GetString()!;
        Assert.Equal("2030-01-06", (await AvailabilityAsync(s.Factory, s, "2030-01-06")).LastDate);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "booking.date_beyond_booking_window"),
            (await AvailabilityAsync(s.Factory, s, "2030-01-07")) is var beyond ? (beyond.Status, beyond.Code) : default);
        AssertProblem(await StaffBookAsync(s, "2030-01-07T08:00:00Z", 2), HttpStatusCode.UnprocessableEntity, "booking.date_beyond_booking_window");
        AssertProblem(await s.Admin.GetAsync($"/api/admin/appointments/{reference}/reschedule-options?date=2030-01-07"), HttpStatusCode.BadRequest, "admin.invalid_appointment_query");
        AssertProblem(await RescheduleAsync(s, reference, "2030-01-07T08:00:00Z", 1), HttpStatusCode.UnprocessableEntity, "booking.date_beyond_booking_window");

        AssertSaved(await PutAsync(s.Admin, 30, 0, 2, 1), changed: true, version: 2); // loosen by one day

        Assert.Equal("2030-01-07", (await AvailabilityAsync(s.Factory, s, "2030-01-07")).LastDate);
        var options = await s.Admin.GetAsync($"/api/admin/appointments/{reference}/reschedule-options?date=2030-01-07");
        Assert.Equal(HttpStatusCode.OK, options.Status);
        Assert.Equal("2030-01-07", options.Body.RootElement.GetProperty("bookingWindow").GetProperty("lastDate").GetString());
        Assert.Equal(HttpStatusCode.OK, (await RescheduleAsync(s, reference, "2030-01-07T08:00:00Z", 1)).Status);

        AssertSaved(await PutAsync(s.Admin, 30, 0, 0, 2), changed: true, version: 3); // only today
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "booking.date_beyond_booking_window"), await PatientBookAsync(s, "2030-01-06T09:00:00Z", 3));
        // The moved appointment (now outside the window) is untouched by the tightening.
        Assert.Equal(["confirmed|2"], await QueryAsync($"SELECT status || '|' || version FROM booking.appointments WHERE reference = '{reference}'"));
    }

    [Fact]
    public async Task Tightening_never_cancels_moves_or_frees_existing_appointments_and_reschedule_follows_the_new_grid()
    {
        await using var s = await SeedAsync(policy: (15, 0, 14));
        var staff = await StaffBookAsync(s, "2030-01-06T08:15:00Z", 1); // valid only on the 15-minute grid
        Assert.Equal(HttpStatusCode.Created, staff.Status);
        var reference = staff.Body.RootElement.GetProperty("reference").GetString()!;
        var snapshot = "SELECT a.status || '|' || a.version || '|' || (a.start_at_utc AT TIME ZONE 'UTC')::text || '|' || a.duration_minutes || '|' || a.buffer_minutes || '|' || a.time_zone_id || '|' || e.is_active " +
                       "FROM booking.appointments a JOIN booking.calendar_entries e ON e.id = a.calendar_entry_id";
        var before = await QueryAsync(snapshot);

        AssertSaved(await PutAsync(s.Admin, 30, 10080, 0, 1), changed: true, version: 2); // tighten all three at once

        Assert.Equal(before, await QueryAsync(snapshot));
        Assert.Equal(0, await CountAsync("booking.appointment_history"));
        Assert.Equal(1, await CountAsync("booking.outbox_messages")); // only the original confirmation, no new event
        var listed = await s.Admin.GetAsync("/api/admin/appointments?from=2030-01-06&to=2030-01-06");
        Assert.Equal(reference, listed.Body.RootElement.GetProperty("items")[0].GetProperty("reference").GetString());

        AssertSaved(await PutAsync(s.Admin, 30, 0, 14, 2), changed: true, version: 3); // reopen the window, keep the 30-minute grid
        Assert.Equal(["2030-01-06T09:00:00Z", "2030-01-06T09:30:00Z"], (await AvailabilityAsync(s.Factory, s, "2030-01-06")).Starts); // 08:15–08:45 still occupied
        var options = await s.Admin.GetAsync($"/api/admin/appointments/{reference}/reschedule-options?date=2030-01-06");
        Assert.Equal(["2030-01-06T08:00:00Z", "2030-01-06T08:30:00Z", "2030-01-06T09:00:00Z", "2030-01-06T09:30:00Z"],
            options.Body.RootElement.GetProperty("slots").EnumerateArray().Select(x => x.GetProperty("startAtUtc").GetString()));
        AssertProblem(await RescheduleAsync(s, reference, "2030-01-06T09:15:00Z", 1), HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");
        Assert.Equal(HttpStatusCode.OK, (await RescheduleAsync(s, reference, "2030-01-06T09:00:00Z", 1)).Status);
    }

    /// <summary>Strips the role claim from requests carrying <c>X-Test-Drop-Role</c>: an authenticated caller without clinic_admin.</summary>
    private sealed class DropRoleOnHeader(Microsoft.AspNetCore.Http.IHttpContextAccessor accessor) : IClaimsTransformation
    {
        private const string Header = "X-Test-Drop-Role";

        public static void Mark(HttpRequestMessage request) => request.Headers.Add(Header, "1");

        public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
        {
            if (accessor.HttpContext?.Request.Headers.ContainsKey(Header) != true || principal.Identity is not ClaimsIdentity identity)
            {
                return Task.FromResult(principal);
            }

            var stripped = new ClaimsIdentity(identity.Claims.Where(c => c.Type != identity.RoleClaimType), identity.AuthenticationType, identity.NameClaimType, identity.RoleClaimType);
            return Task.FromResult(new ClaimsPrincipal(stripped));
        }
    }
}
