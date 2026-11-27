using System.Net;
using System.Text.Json;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Features.AdminReports;
using DentalClinic.Modules.Booking.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>
/// MVP-015 (DEC-027) exact appointment report on real PostgreSQL: current-status snapshot by CURRENT scheduled date,
/// each appointment once, inclusive clinic-local dates with DST-correct half-open UTC bounds, validation, authorization,
/// privacy and no side effects. "Now" is Saturday 2030-01-05 12:00 Cairo (UTC+2).
/// </summary>
public sealed class AppointmentReportTests(PostgresDatabaseFixture database) : AdminTestBase(database)
{
    private const string Url = "/api/admin/reports/appointments";

    private static readonly string[] Fields = ["cancelled", "checkedIn", "completed", "confirmed", "from", "inProgress", "noShow", "timeZone", "to", "total"];

    private async Task<(ApiFactory Factory, AdminBrowser Admin)> ArrangeAsync(ManualTimeProvider? clock = null)
    {
        await ArrangeEmptyDatabaseAsync();
        var factory = DevFactory(clock: clock);
        await ProvisionAsync(factory);
        return (factory, await SignedInAsync(factory));
    }

    private static async Task<JsonElement> ReportAsync(AdminBrowser admin, string query = "")
    {
        var response = await admin.GetAsync(Url + query);
        Assert.True(response.Status == HttpStatusCode.OK, $"{query}: {(int)response.Status} {response.Body.RootElement}");
        return response.Body.RootElement;
    }

    private static string Counts(JsonElement r) => string.Join(',', new[] { "total", "confirmed", "checkedIn", "inProgress", "completed", "cancelled", "noShow" }
        .Select(f => r.GetProperty(f).GetInt32()));

    /// <summary>A calendar entry + appointment at an exact UTC instant (its own random doctor: no overlaps).</summary>
    private async Task InsertAsync(string startUtc, string status = "confirmed", int count = 1)
    {
        await using var connection = await OpenConnectionAsync();
        for (var i = 0; i < count; i++)
        {
            var entry = Guid.CreateVersion7();
            var doctor = Guid.CreateVersion7();
            await ExecuteAsync(connection,
                "INSERT INTO booking.calendar_entries VALUES (@e, @d, 'appointment', @s, @s + interval '30 minutes', @active, now(), now())",
                ("e", entry), ("d", doctor), ("s", Utc(startUtc)), ("active", status != "cancelled"));
            await ExecuteAsync(connection,
                "INSERT INTO booking.appointments (id, reference, patient_id, verification_proof_id, doctor_id, service_id, calendar_entry_id, status, start_at_utc, end_at_utc, duration_minutes, buffer_minutes, time_zone_id, created_at_utc, updated_at_utc, version) " +
                "VALUES (gen_random_uuid(), @r, gen_random_uuid(), gen_random_uuid(), @d, gen_random_uuid(), @e, @st, @s, @s + interval '30 minutes', 30, 0, 'Africa/Cairo', now(), now(), 1)",
                ("r", Reference()), ("d", doctor), ("e", entry), ("st", status), ("s", Utc(startUtc)));
        }
    }

    private static string Reference()
    {
        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        var chars = Enumerable.Range(0, 10).Select(_ => alphabet[System.Security.Cryptography.RandomNumberGenerator.GetInt32(alphabet.Length)]).ToArray();
        return $"DC-{new string(chars, 0, 5)}-{new string(chars, 5, 5)}";
    }

    private async Task<string> BookingSnapshotAsync()
    {
        await using var connection = await OpenConnectionAsync();
        var rows = new List<string>();
        foreach (var table in new[] { "appointments", "calendar_entries", "appointment_history", "admin_operations", "outbox_messages", "staff_bookings" })
        {
            rows.AddRange(await QueryStringsAsync(connection, $"SELECT row_to_json(t)::text FROM booking.{table} t ORDER BY 1"));
        }

        return string.Join('\n', rows);
    }

    private static Task<AdminResponse> StaffBookAsync(AdminBrowser admin, Guid doctor, Guid service, string startUtc, int phone) =>
        admin.SendAsync(HttpMethod.Post, "/api/admin/appointments",
            new { patientName = "Report Patient", phone = Phone(phone), doctorId = doctor, serviceId = service, startAtUtc = startUtc },
            customize: r => r.Headers.Add("Idempotency-Key", NewKey()));

    private static async Task<int> CommandAsync(AdminBrowser admin, string reference, string action, object body)
    {
        var response = await admin.SendAsync(HttpMethod.Post, $"/api/admin/appointments/{reference}/{action}", body, customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        Assert.True(response.Status == HttpStatusCode.OK, $"{action}: {(int)response.Status} {response.Body.RootElement}");
        return response.Body.RootElement.GetProperty("version").GetInt32();
    }

    [Fact]
    public async Task Every_status_is_counted_exactly_once_by_current_status_for_staff_and_patient_bookings_whatever_their_history()
    {
        Database.SkipIfUnavailable();
        var clock = new ManualTimeProvider(Now);
        var (factory, admin) = await ArrangeAsync(clock);
        await using var host = factory;
        var (doctor, service) = await SeedBookableAsync(duration: 30, buffer: 0, weekday: 6, start: "12:00", end: "18:00"); // Saturday (today)
        string Local(string hm) => $"2030-01-05T{int.Parse(hm[..2], System.Globalization.CultureInfo.InvariantCulture) - 2:D2}:{hm[3..]}:00Z";

        var refs = new Dictionary<string, string>();
        foreach (var (name, time, phone) in new[] { ("A", "12:30", 1701), ("B", "13:00", 1702), ("C", "13:30", 1703), ("D", "14:00", 1704), ("E", "14:30", 1705), ("H", "15:30", 1708) })
        {
            var booked = await StaffBookAsync(admin, doctor, service, Local(time), phone);
            Assert.True(booked.Status == HttpStatusCode.Created, booked.Body.RootElement.ToString());
            refs[name] = booked.Body.RootElement.GetProperty("reference").GetString()!;
        }

        using (var client = factory.CreateClient())
        {
            var token = await VerifyPhoneAsync(factory, client, Phone(1706));
            var online = await PostAsync(client, "/api/appointments", Booking(doctor, service, Local("15:00"), token), NewKey());
            Assert.Equal(HttpStatusCode.Created, online.Status);
            refs["F"] = online.Body.RootElement.GetProperty("reference").GetString()!; // patient source
        }

        var v = await CommandAsync(admin, refs["A"], "status", new { status = "checked_in", expectedVersion = 1 });
        v = await CommandAsync(admin, refs["A"], "status", new { status = "in_progress", expectedVersion = v });
        await CommandAsync(admin, refs["A"], "status", new { status = "completed", expectedVersion = v });
        await CommandAsync(admin, refs["B"], "cancel", new { expectedVersion = 1, reason = "Called to cancel" });
        await CommandAsync(admin, refs["C"], "status", new { status = "checked_in", expectedVersion = 1 });
        v = await CommandAsync(admin, refs["D"], "status", new { status = "checked_in", expectedVersion = 1 });
        await CommandAsync(admin, refs["D"], "status", new { status = "in_progress", expectedVersion = v });
        await CommandAsync(admin, refs["F"], "cancel", new { expectedVersion = 1, reason = "Patient phoned" });
        // A patient self-service cancellation (actor patient), as MVP-009 records it.
        await InsertAsync("2030-01-05T14:00:00Z", "cancelled");
        await ExecuteAsync("INSERT INTO booking.appointment_history (id, appointment_id, operation_id, action, staff_account_id, from_status, to_status, from_start_at_utc, from_end_at_utc, to_start_at_utc, to_end_at_utc, reason, version_after, occurred_at_utc, from_time_zone_id, to_time_zone_id, actor, patient_actor_id) " +
            "SELECT gen_random_uuid(), a.id, gen_random_uuid(), 'cancelled', NULL, 'confirmed', 'cancelled', a.start_at_utc, a.end_at_utc, a.start_at_utc, a.end_at_utc, NULL, 2, now(), 'Africa/Cairo', 'Africa/Cairo', 'patient', a.patient_id FROM booking.appointments a WHERE a.start_at_utc = '2030-01-05T14:00:00Z'");
        clock.Advance(TimeSpan.FromMinutes(165)); // 14:45 local: E (14:30) is past its 15-minute grace
        admin.Dispose();
        admin = await SignedInAsync(factory);
        await CommandAsync(admin, refs["E"], "status", new { status = "no_show", expectedVersion = 1 });
        var before = await BookingSnapshotAsync();

        var report = await ReportAsync(admin, "?from=2030-01-05&to=2030-01-05");

        // total, confirmed, checkedIn, inProgress, completed, cancelled (staff, staff on a patient booking, patient), noShow
        Assert.Equal("8,1,1,1,1,3,1", Counts(report));
        Assert.True(await ScalarAsync("SELECT count(*) FROM booking.appointment_history") > 8); // many history rows, counted once each
        Assert.True(await ScalarAsync("SELECT count(*) FROM booking.outbox_messages") > 8);
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM booking.appointments a JOIN booking.calendar_entries e ON e.id = a.calendar_entry_id WHERE a.reference = '{refs["E"]}' AND a.status = 'no_show' AND e.is_active"));
        Assert.Equal(before, await BookingSnapshotAsync()); // the report writes nothing
        admin.Dispose();
    }

    [Fact]
    public async Task Inclusive_clinic_local_dates_use_half_open_utc_bounds_through_winter_summer_dst_and_year_changes()
    {
        Database.SkipIfUnavailable();
        var (factory, admin) = await ArrangeAsync();
        await using var host = factory;
        var cairo = TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo");
        Assert.Equal(TimeSpan.FromHours(2), cairo.GetUtcOffset(new DateTime(2030, 1, 5, 12, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(TimeSpan.FromHours(3), cairo.GetUtcOffset(new DateTime(2030, 7, 7, 12, 0, 0, DateTimeKind.Utc)));

        // Winter (UTC+2): 2030-01-05 local = [2030-01-04T22:00Z, 2030-01-05T22:00Z).
        await InsertAsync("2030-01-04T21:59:59.999999Z", "completed"); // previous day
        await InsertAsync("2030-01-04T22:00:00Z", "completed"); // first instant: included
        await InsertAsync("2030-01-05T21:59:59.999999Z", "cancelled"); // last microsecond: included
        await InsertAsync("2030-01-05T22:00:00Z", "no_show"); // first instant of to+1: excluded
        // Summer (UTC+3): 2030-07-07 local = [2030-07-06T21:00Z, 2030-07-07T21:00Z).
        await InsertAsync("2030-07-06T20:59:59.999999Z");
        await InsertAsync("2030-07-06T21:00:00Z");
        await InsertAsync("2030-07-07T20:59:59.999999Z");
        await InsertAsync("2030-07-07T21:00:00Z");
        // Spring forward, Friday 2030-04-26 (00:00 -> 01:00): a 23-hour local day [2030-04-25T22:00Z, 2030-04-26T21:00Z).
        await InsertAsync("2030-04-25T21:59:59.999999Z");
        await InsertAsync("2030-04-25T22:00:00Z");
        await InsertAsync("2030-04-26T20:59:59.999999Z");
        await InsertAsync("2030-04-26T21:00:00Z");
        // Fall back, Thursday 2030-10-31 (24:00 -> 23:00): a 25-hour local day [2030-10-30T21:00Z, 2030-10-31T22:00Z).
        await InsertAsync("2030-10-30T20:59:59.999999Z");
        await InsertAsync("2030-10-30T21:00:00Z");
        await InsertAsync("2030-10-31T21:59:59.999999Z");
        await InsertAsync("2030-10-31T22:00:00Z");
        // Year and month change: 2029-12-31 .. 2030-01-01 local = [2029-12-30T22:00Z, 2030-01-01T22:00Z).
        await InsertAsync("2029-12-30T21:59:59.999999Z");
        await InsertAsync("2029-12-31T21:59:59Z"); // 23:59:59 local on Dec 31
        await InsertAsync("2030-01-01T21:59:59.999999Z");
        await InsertAsync("2030-01-01T22:00:00Z"); // 00:00 local on Jan 2

        Assert.Equal("2,0,0,0,1,1,0", Counts(await ReportAsync(admin, "?from=2030-01-05&to=2030-01-05")));
        Assert.Equal("2,2,0,0,0,0,0", Counts(await ReportAsync(admin, "?from=2030-07-07&to=2030-07-07")));
        Assert.Equal("2,2,0,0,0,0,0", Counts(await ReportAsync(admin, "?from=2030-04-26&to=2030-04-26")));
        Assert.Equal("1,1,0,0,0,0,0", Counts(await ReportAsync(admin, "?from=2030-04-25&to=2030-04-25"))); // its last microsecond only
        Assert.Equal("2,2,0,0,0,0,0", Counts(await ReportAsync(admin, "?from=2030-10-31&to=2030-10-31")));
        Assert.Equal("2,2,0,0,0,0,0", Counts(await ReportAsync(admin, "?from=2029-12-31&to=2030-01-01")));
        Assert.Equal(20, (await ReportAsync(admin, "?from=2029-12-30&to=2030-12-25")).GetProperty("total").GetInt32()); // a 361-day range
        admin.Dispose();
    }

    [Fact]
    public async Task More_than_one_admin_page_is_counted_exactly_by_one_bounded_aggregate_without_patient_data()
    {
        Database.SkipIfUnavailable();
        var (factory, admin) = await ArrangeAsync();
        await using var host = factory;
        foreach (var status in new[] { "confirmed", "checked_in", "in_progress", "completed", "cancelled", "no_show" })
        {
            await InsertAsync("2030-01-06T08:00:00Z", status, count: 25);
        }

        var list = await admin.GetAsync("/api/admin/appointments?from=2030-01-06&to=2030-01-06&limit=100");
        var report = await ReportAsync(admin, "?from=2030-01-06&to=2030-01-06");

        Assert.Equal(100, list.Body.RootElement.GetProperty("items").GetArrayLength());
        Assert.NotEqual(JsonValueKind.Null, list.Body.RootElement.GetProperty("nextCursor").ValueKind); // the list is paginated…
        Assert.Equal("150,25,25,25,25,25,25", Counts(report)); // …the report is exact

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
        var sql = AppointmentReportEndpoint.CountByStatus(db, new DateTime(2030, 1, 5, 22, 0, 0, DateTimeKind.Utc), new DateTime(2030, 1, 6, 22, 0, 0, DateTimeKind.Utc)).ToQueryString();
        Assert.Contains("GROUP BY a.status", sql, StringComparison.Ordinal);
        Assert.Contains("count(*)", sql, StringComparison.Ordinal);
        Assert.Contains("a.start_at_utc >=", sql, StringComparison.Ordinal);
        Assert.Contains("a.start_at_utc <", sql, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(sql, @"\bFROM\b"));
        Assert.DoesNotContain("patient", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("history", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("outbox", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LIMIT", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("JOIN", sql, StringComparison.OrdinalIgnoreCase);
        admin.Dispose();
    }

    [Fact]
    public async Task A_reschedule_across_days_moves_the_same_appointment_and_a_cancellation_still_counts_it_once()
    {
        Database.SkipIfUnavailable();
        var (factory, admin) = await ArrangeAsync();
        await using var host = factory;
        var (doctor, service) = await SeedBookableAsync(duration: 30, buffer: 0, weekday: 0, start: "10:00", end: "12:00");
        await InsertWorkingHoursAsync(doctor, 1, "10:00", "12:00"); // Monday too
        var booked = await StaffBookAsync(admin, doctor, service, "2030-01-06T08:00:00Z", 1720);
        var reference = booked.Body.RootElement.GetProperty("reference").GetString()!;
        const string Both = "?from=2030-01-06&to=2030-01-07";

        Assert.Equal("1,1,0,0,0,0,0", Counts(await ReportAsync(admin, "?from=2030-01-06&to=2030-01-06")));
        var v = await CommandAsync(admin, reference, "reschedule", new { startAtUtc = "2030-01-07T09:00:00Z", expectedVersion = 1, reason = "Moved by phone" });

        Assert.Equal("0,0,0,0,0,0,0", Counts(await ReportAsync(admin, "?from=2030-01-06&to=2030-01-06"))); // empty day: all zero
        Assert.Equal("1,1,0,0,0,0,0", Counts(await ReportAsync(admin, "?from=2030-01-07&to=2030-01-07")));
        Assert.Equal("1,1,0,0,0,0,0", Counts(await ReportAsync(admin, Both))); // once, not twice
        await CommandAsync(admin, reference, "cancel", new { expectedVersion = v, reason = "Cannot come" });
        var history = await ScalarAsync("SELECT count(*) FROM booking.appointment_history");

        Assert.Equal("1,0,0,0,0,1,0", Counts(await ReportAsync(admin, Both))); // the current snapshot changed on refresh
        Assert.Equal(2, history);
        Assert.Equal(history, await ScalarAsync("SELECT count(*) FROM booking.appointment_history")); // reports never write history
        admin.Dispose();
    }

    [Fact]
    public async Task Defaults_are_the_clinic_local_today_and_an_empty_period_is_all_zero()
    {
        Database.SkipIfUnavailable();
        // 23:30Z on 2030-01-04 is already Saturday 01:30 in Cairo: the default follows the clinic zone, not UTC.
        var (factory, admin) = await ArrangeAsync(new ManualTimeProvider(new DateTimeOffset(2030, 1, 4, 23, 30, 0, TimeSpan.Zero)));
        await using var host = factory;

        var report = await ReportAsync(admin);
        var onlyFrom = await ReportAsync(admin, "?from=2030-02-01");

        Assert.Equal("2030-01-05", report.GetProperty("from").GetString());
        Assert.Equal("2030-01-05", report.GetProperty("to").GetString());
        Assert.Equal("Africa/Cairo", report.GetProperty("timeZone").GetString());
        Assert.Equal("0,0,0,0,0,0,0", Counts(report));
        Assert.Equal("2030-02-01", onlyFrom.GetProperty("to").GetString()); // to defaults to from
        Assert.Equal(Fields, report.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(200, (int)(await admin.GetAsync(Url + "?from=2030-01-01&to=2031-01-01")).Status); // 366 days inclusive
        Assert.Equal(200, (int)(await admin.GetAsync(Url + "?from=0001-01-02&to=0001-01-02")).Status); // lowest supported date
        Assert.Equal(200, (int)(await admin.GetAsync(Url + "?from=9999-12-30&to=9999-12-30")).Status); // highest supported date
        admin.Dispose();
    }

    [Theory]
    [InlineData("?from=2030-13-01", "from")]
    [InlineData("?from=abc", "from")]
    [InlineData("?from=2030-1-5", "from")]
    [InlineData("?to=2030-02-30", "to")]
    [InlineData("?from=2030-01-02&to=2030-01-01", "to")]
    [InlineData("?from=2030-01-01&to=2031-01-02", "to")] // 367 days
    [InlineData("?from=0001-01-01&to=0001-01-02", "from")]
    [InlineData("?from=9999-12-31", "from")]
    [InlineData("?from=2030-01-05&to=9999-12-31", "to")]
    public async Task Invalid_queries_are_a_deterministic_400_with_the_field(string query, string field)
    {
        Database.SkipIfUnavailable();
        var (factory, admin) = await ArrangeAsync();
        await using var host = factory;

        var response = await admin.GetAsync(Url + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.Status);
        Assert.Equal("admin.invalid_report_query", response.Code);
        Assert.True(response.Body.RootElement.GetProperty("errors").TryGetProperty(field, out _), response.Body.RootElement.ToString());
        Assert.False(response.Body.RootElement.TryGetProperty("total", out _)); // never a speculative count
        admin.Dispose();
    }

    [Fact]
    public async Task Without_a_booking_policy_the_report_is_503_and_never_a_false_zero()
    {
        Database.SkipIfUnavailable();
        var (factory, admin) = await ArrangeAsync();
        await using var host = factory;
        await InsertAsync("2030-01-05T10:00:00Z");
        await ExecuteAsync("TRUNCATE booking.booking_policy_history, booking.booking_policy");

        var response = await admin.GetAsync(Url);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.Status);
        Assert.Equal("admin.clinic_timezone_not_configured", response.Code);
        Assert.False(response.Body.RootElement.TryGetProperty("total", out _));
        admin.Dispose();
    }

    [Fact]
    public async Task Only_a_signed_in_admin_can_read_it_and_the_response_is_no_store_without_personal_data()
    {
        Database.SkipIfUnavailable();
        var (factory, admin) = await ArrangeAsync();
        await using var host = factory;
        var (doctor, service) = await SeedBookableAsync(duration: 30, buffer: 0, weekday: 0, start: "10:00", end: "12:00");
        Assert.Equal(HttpStatusCode.Created, (await StaffBookAsync(admin, doctor, service, "2030-01-06T08:00:00Z", 1730)).Status);
        using var anonymous = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = ApiFactory.BaseAddress });

        var refused = await anonymous.GetAsync(Url + "?from=2030-01-06", Ct);
        var report = await admin.GetAsync(Url + "?from=2030-01-06");

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.DoesNotContain("total", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, report.Status);
        AssertNoStore(report.Raw);
        var raw = report.Body.RootElement.ToString();
        Assert.Equal(Fields, report.Body.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("Report Patient", raw, StringComparison.Ordinal);
        Assert.DoesNotContain(Phone(1730), raw, StringComparison.Ordinal);
        Assert.DoesNotContain("DC-", raw, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await admin.SendAsync(HttpMethod.Post, Url, new { })).Status); // read-only route
        admin.Dispose();
    }
}
