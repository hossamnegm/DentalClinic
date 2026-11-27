using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Features.PatientSelfService;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>
/// MVP-014 (DEC-026) manual No-show on real PostgreSQL. "Now" starts Saturday 2030-01-05 12:00 Cairo; the doctor works
/// Sunday 10:00–13:00 (grid 30, lead 0) with a 30 + 10 min service; the appointment under test is Sunday 10:00 local
/// (08:00Z), occupying 08:00–08:40Z. The clock is moved explicitly to just before / exactly at start + 15 minutes.
/// </summary>
public sealed class NoShowTests(PostgresDatabaseFixture database) : AdminTestBase(database)
{
    private const string Ten = "2030-01-06T08:00:00Z";
    private static readonly DateTime Start = DateTime.Parse(Ten, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal);

    private sealed class Seeded(ApiFactory factory, ManualTimeProvider clock, AdminBrowser admin, string reference, Guid doctor, Guid service, Guid staffId) : IAsyncDisposable
    {
        public ApiFactory Factory => factory;

        public ManualTimeProvider Clock => clock;

        /// <summary>Replaced after every clock move: a session does not survive a day-long jump of the server clock.</summary>
        public AdminBrowser Admin { get; set; } = admin;

        public string Reference => reference;

        public Guid Doctor => doctor;

        public Guid Service => service;

        public Guid StaffId => staffId;

        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private async Task<Seeded> SeedAsync()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(duration: 30, buffer: 10, weekday: 0, start: "10:00", end: "13:00");
        var clock = new ManualTimeProvider(Now);
        var factory = DevFactory(clock: clock);
        await ProvisionAsync(factory);
        var admin = await SignedInAsync(factory);
        var booked = await admin.SendAsync(HttpMethod.Post, "/api/admin/appointments",
            new { patientName = "No Show Patient", phone = Phone(1401), doctorId = doctor, serviceId = service, startAtUtc = Ten },
            customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        Assert.True(booked.Status == HttpStatusCode.Created, booked.Body.RootElement.ToString());
        var staffId = Guid.Parse((string)(await ScalarTextAsync($"SELECT id::text FROM identity_access.staff_accounts WHERE username = '{AdminUser}'"))!);
        return new Seeded(factory, clock, admin, booked.Body.RootElement.GetProperty("reference").GetString()!, doctor, service, staffId);
    }

    /// <summary>Moves the server clock to the appointment start plus <paramref name="offset"/> and signs in again.</summary>
    private static async Task At(Seeded s, TimeSpan offset)
    {
        s.Clock.Advance(Start + offset - s.Clock.GetUtcNow().UtcDateTime);
        s.Admin.Dispose();
        s.Admin = await SignedInAsync(s.Factory);
    }

    private static Task<AdminResponse> StatusAsync(Seeded s, string status, int version, string? key = null, string? reason = null) =>
        s.Admin.SendAsync(HttpMethod.Post, $"/api/admin/appointments/{s.Reference}/status", new { status, expectedVersion = version, reason },
            customize: r => r.Headers.Add("Idempotency-Key", key ?? NewKey()));

    private async Task<JsonElement> DetailAsync(Seeded s)
    {
        var detail = await s.Admin.GetAsync($"/api/admin/appointments/{s.Reference}");
        Assert.Equal(HttpStatusCode.OK, detail.Status);
        return detail.Body.RootElement;
    }

    private static string[] Actions(JsonElement detail) => [.. detail.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()!)];

    private async Task<string> RowsSnapshotAsync()
    {
        await using var connection = await OpenConnectionAsync();
        var rows = new List<string>();
        foreach (var table in new[] { "appointments", "calendar_entries", "appointment_history", "admin_operations", "outbox_messages" })
        {
            rows.AddRange(await QueryStringsAsync(connection, $"SELECT row_to_json(t)::text FROM booking.{table} t ORDER BY 1"));
        }

        return string.Join('\n', rows);
    }

    private static void AssertProblem(AdminResponse response, HttpStatusCode status, string code)
    {
        Assert.True(response.Status == status, $"expected {(int)status} {code}, got {(int)response.Status} {response.Body.RootElement}");
        Assert.Equal(code, response.Code);
    }

    [Fact]
    public async Task No_show_is_refused_at_14_59_without_writes_and_accepted_at_exactly_15_00_keeping_the_interval_occupied()
    {
        await using var s = await SeedAsync();
        const string Entry = "SELECT e.is_active::text || '|' || e.start_at_utc || '|' || e.end_at_utc || '|' || a.duration_minutes || '|' || a.buffer_minutes FROM booking.appointments a JOIN booking.calendar_entries e ON e.id = a.calendar_entry_id";
        var entryBefore = await ScalarTextAsync(Entry);

        await At(s, TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));
        var early = await DetailAsync(s);
        var before = await RowsSnapshotAsync();
        var refused = await StatusAsync(s, "no_show", 1);

        Assert.Equal(["checked_in", "cancel"], Actions(early)); // not yet eligible; started, so no reschedule
        Assert.Equal(Start.AddMinutes(15), early.GetProperty("noShowAllowedFromUtc").GetDateTime());
        AssertProblem(refused, HttpStatusCode.Conflict, "booking.no_show_grace_not_elapsed");
        Assert.Equal(before, await RowsSnapshotAsync()); // zero writes: no history, idempotency, outbox or version change

        await At(s, TimeSpan.FromMinutes(15));
        Assert.Equal(["checked_in", "cancel", "no_show"], Actions(await DetailAsync(s)));
        var key = NewKey();
        var marked = await StatusAsync(s, "no_show", 1, key, "Patient did not come");
        var replay = await StatusAsync(s, "no_show", 1, key, "Patient did not come");

        Assert.Equal(HttpStatusCode.OK, marked.Status);
        Assert.Equal("no_show", marked.Body.RootElement.GetProperty("status").GetString());
        Assert.Equal(2, marked.Body.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(HttpStatusCode.OK, replay.Status);
        Assert.Equal("true", replay.Raw.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(marked.Body.RootElement.GetProperty("historyId").GetGuid(), replay.Body.RootElement.GetProperty("historyId").GetGuid());
        Assert.Equal(entryBefore, await ScalarTextAsync(Entry)); // still active, same interval, same booked duration/buffer
        Assert.Equal($"status_changed|confirmed|no_show|{s.StaffId}|Patient did not come|2|staff",
            await ScalarTextAsync("SELECT action || '|' || from_status || '|' || to_status || '|' || staff_account_id || '|' || reason || '|' || version_after || '|' || actor FROM booking.appointment_history"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.admin_operations WHERE operation = 'status_changed'"));
        var payload = (string)(await ScalarTextAsync("SELECT payload::text FROM booking.outbox_messages WHERE type = 'booking.appointment_status_changed.v1' AND status = 'pending'"))!;
        Assert.Equal("no_show", await ScalarTextAsync("SELECT payload->>'toStatus' FROM booking.outbox_messages WHERE type = 'booking.appointment_status_changed.v1'"));
        Assert.DoesNotContain("did not come", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("No Show Patient", payload, StringComparison.Ordinal);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.outbox_messages WHERE type = 'booking.appointment_status_changed.v1'"));

        var detail = await DetailAsync(s);
        Assert.Equal("no_show", detail.GetProperty("status").GetString());
        Assert.Empty(Actions(detail));
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("noShowAllowedFromUtc").ValueKind);
        var list = await s.Admin.GetAsync("/api/admin/appointments?from=2030-01-06&to=2030-01-06&status=no_show");
        Assert.Equal(HttpStatusCode.OK, list.Status);
        Assert.Equal([s.Reference], list.Body.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("reference").GetString()));
    }

    [Fact]
    public async Task A_no_show_is_terminal_and_its_interval_including_the_buffer_stays_unavailable_for_new_bookings()
    {
        await using var s = await SeedAsync();
        await At(s, TimeSpan.FromMinutes(15)); // marked before the scheduled end (08:30) and before the buffer ends (08:40)
        Assert.Equal(HttpStatusCode.OK, (await StatusAsync(s, "no_show", 1)).Status);
        var before = await RowsSnapshotAsync();

        AssertProblem(await StatusAsync(s, "checked_in", 2), HttpStatusCode.Conflict, "booking.invalid_state_transition");
        AssertProblem(await StatusAsync(s, "no_show", 2), HttpStatusCode.Conflict, "booking.invalid_state_transition");
        AssertProblem(await s.Admin.SendAsync(HttpMethod.Post, $"/api/admin/appointments/{s.Reference}/cancel", new { expectedVersion = 2, reason = "Too late" },
            customize: r => r.Headers.Add("Idempotency-Key", NewKey())), HttpStatusCode.Conflict, "booking.invalid_state_transition");
        AssertProblem(await s.Admin.SendAsync(HttpMethod.Post, $"/api/admin/appointments/{s.Reference}/reschedule",
            new { startAtUtc = "2030-01-06T10:00:00Z", expectedVersion = 2, reason = "Move" }, customize: r => r.Headers.Add("Idempotency-Key", NewKey())),
            HttpStatusCode.Conflict, "booking.appointment_not_reschedulable");
        Assert.Equal(before, await RowsSnapshotAsync());

        // 08:30Z (10:30 local) is on the grid and after the treatment ends, but inside the 10-minute buffer: still occupied.
        using var client = s.Factory.CreateClient();
        using (var availability = JsonDocument.Parse(await client.GetStringAsync($"/api/availability?doctorId={s.Doctor}&serviceId={s.Service}&date={Sunday}", Ct)))
        {
            var starts = availability.RootElement.GetProperty("slots").EnumerateArray().Select(x => x.GetProperty("startAtUtc").GetString()).ToList();
            Assert.DoesNotContain("2030-01-06T08:30:00Z", starts);
            Assert.Contains("2030-01-06T09:00:00Z", starts);
        }

        var overlapping = await s.Admin.SendAsync(HttpMethod.Post, "/api/admin/appointments",
            new { patientName = "Other Patient", phone = Phone(1402), doctorId = s.Doctor, serviceId = s.Service, startAtUtc = "2030-01-06T08:30:00Z" },
            customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        AssertProblem(overlapping, HttpStatusCode.Conflict, "booking.slot_unavailable");
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.calendar_entries WHERE is_active"));
    }

    [Fact]
    public async Task A_late_patient_can_still_be_checked_in_after_the_grace_and_nothing_is_ever_marked_automatically()
    {
        await using var s = await SeedAsync();

        await At(s, TimeSpan.FromHours(3)); // long after the grace and the interval: still confirmed, nothing automatic
        Assert.Equal("confirmed", (await DetailAsync(s)).GetProperty("status").GetString());
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM booking.appointment_history"));
        var checkIn = await StatusAsync(s, "checked_in", 1);
        var noShowAfterCheckIn = await StatusAsync(s, "no_show", 2);

        Assert.Equal(HttpStatusCode.OK, checkIn.Status);
        AssertProblem(noShowAfterCheckIn, HttpStatusCode.Conflict, "booking.invalid_state_transition");
        Assert.DoesNotContain("no_show", Actions(await DetailAsync(s)));
    }

    [Theory]
    [InlineData("checked_in")]
    [InlineData("in_progress")]
    [InlineData("completed")]
    [InlineData("cancelled")]
    public async Task No_show_from_any_state_but_confirmed_is_an_invalid_transition_not_a_grace_error(string state)
    {
        await using var s = await SeedAsync();
        var version = 1;
        foreach (var step in new[] { "checked_in", "in_progress", "completed" }.TakeWhile(_ => state != "cancelled"))
        {
            Assert.Equal(HttpStatusCode.OK, (await StatusAsync(s, step, version++)).Status);
            if (step == state)
            {
                break;
            }
        }

        if (state == "cancelled")
        {
            Assert.Equal(HttpStatusCode.OK, (await s.Admin.SendAsync(HttpMethod.Post, $"/api/admin/appointments/{s.Reference}/cancel",
                new { expectedVersion = 1, reason = "Called to cancel" }, customize: r => r.Headers.Add("Idempotency-Key", NewKey()))).Status);
            version = 2;
        }

        await At(s, TimeSpan.FromMinutes(30));
        var before = await RowsSnapshotAsync();

        AssertProblem(await StatusAsync(s, "no_show", version), HttpStatusCode.Conflict, "booking.invalid_state_transition");
        Assert.Equal(before, await RowsSnapshotAsync());
    }

    [Fact]
    public async Task Two_simultaneous_no_show_attempts_commit_exactly_one_transition()
    {
        await using var s = await SeedAsync();
        await At(s, TimeSpan.FromMinutes(20));

        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => SendRawAsync(s, $"/api/admin/appointments/{s.Reference}/status",
            new { status = "no_show", expectedVersion = 1 }, NewKey())));

        Assert.Equal(1, results.Count(r => r == HttpStatusCode.OK));
        Assert.Equal(1, results.Count(r => r == HttpStatusCode.PreconditionFailed)); // the loser saw the bumped version
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.appointment_history"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.outbox_messages WHERE type = 'booking.appointment_status_changed.v1'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.appointments WHERE status = 'no_show' AND version = 2"));
    }

    [Fact]
    public void The_grace_is_an_exact_utc_duration_even_across_a_daylight_saving_jump_and_patients_cannot_cancel_a_no_show()
    {
        // Cairo moves 00:00 -> 01:00 on Friday 2030-04-26. A start at 23:50 local (21:50Z) becomes eligible 15 real minutes
        // later (22:05Z = 01:05 local), not at a wall-clock 00:05.
        var start = new DateTime(2030, 4, 25, 21, 50, 0, DateTimeKind.Utc);
        Assert.False(NoShowPolicy.IsEligible(start, start.AddMinutes(15).AddTicks(-1)));
        Assert.True(NoShowPolicy.IsEligible(start, start.AddMinutes(15)));
        Assert.Equal(new DateTime(2030, 4, 25, 22, 5, 0, DateTimeKind.Utc), NoShowPolicy.EligibleFromUtc(start));

        Assert.Equal("no_show", AppointmentTransitions.ToApi(AppointmentStatus.NoShow));
        Assert.Equal(AppointmentStatus.NoShow, AppointmentTransitions.FromApi("no_show"));
        Assert.True(AppointmentTransitions.IsTerminal(AppointmentStatus.NoShow));
        Assert.Equal([AppointmentStatus.CheckedIn, AppointmentStatus.Cancelled, AppointmentStatus.NoShow], AppointmentTransitions.From(AppointmentStatus.Confirmed));
        Assert.All(new[] { AppointmentStatus.CheckedIn, AppointmentStatus.InProgress, AppointmentStatus.Completed, AppointmentStatus.Cancelled },
            from => Assert.False(AppointmentTransitions.IsAllowed(from, AppointmentStatus.NoShow)));
        Assert.Equal("status", PatientCancellationPolicy.Blocker(AppointmentStatus.NoShow, start.AddDays(2), start)); // online cancel stays refused
    }

    private async Task<HttpStatusCode> SendRawAsync(Seeded s, string path, object body, string key)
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
        using var response = await client.SendAsync(request, Ct);
        return response.StatusCode;
    }

    private async Task<string?> ScalarTextAsync(string sql)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = new Npgsql.NpgsqlCommand(sql, connection);
        return (await command.ExecuteScalarAsync(Ct))?.ToString();
    }
}
