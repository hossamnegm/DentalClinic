using System.Net;
using System.Text.Json;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Features.AdminCalendarBlocks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>
/// MVP-008 staff manual calendar blocks on real PostgreSQL. "Now" is Saturday 2030-01-05 12:00 Cairo (UTC+2 in
/// January); the seeded doctor works Sunday 10:00–12:00 local (08:00Z–10:00Z) with a 30-minute service.
/// </summary>
public sealed class CalendarBlockTests(PostgresDatabaseFixture database) : AdminTestBase(database)
{
    private const string Blocks = "/api/admin/calendar/blocks";
    private const string Reason = "Fictional staff training";

    private sealed record Seeded(ApiFactory Factory, AdminBrowser Admin, Guid Doctor, Guid Service, CapturingLoggerProvider Logs) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private async Task<Seeded> SeedAsync(Action<IServiceCollection>? configure = null, ManualTimeProvider? clock = null)
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(duration: 30, buffer: 0, weekday: 0, start: "10:00", end: "12:00");
        var logs = new CapturingLoggerProvider();
        var factory = DevFactory(clock: clock, configure: services =>
        {
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logs);
            configure?.Invoke(services);
        });
        await ProvisionAsync(factory);
        return new Seeded(factory, await SignedInAsync(factory), doctor, service, logs);
    }

    private static Task<AdminResponse> CreateBlock(Seeded s, string start, string end, string reason = Reason, string? key = null, Guid? doctor = null) =>
        s.Admin.SendAsync(HttpMethod.Post, Blocks, new { doctorId = doctor ?? s.Doctor, start, end, reason },
            customize: r => r.Headers.Add("Idempotency-Key", key ?? NewKey()));

    private static Task<AdminResponse> Release(Seeded s, Guid id, int expectedVersion) =>
        s.Admin.SendAsync(HttpMethod.Post, $"{Blocks}/{id}/release", new { expectedVersion });

    private static Guid IdOf(AdminResponse r) => r.Body.RootElement.GetProperty("id").GetGuid();

    private static void AssertProblem(AdminResponse r, HttpStatusCode status, string code)
    {
        Assert.True(r.Status == status, $"expected {(int)status} {code}, got {(int)r.Status} {r.Body.RootElement}");
        Assert.Equal(code, r.Code);
    }

    private async Task<(HttpStatusCode Status, string? Reference)> BookAsync(Seeded s, string start, int phone)
    {
        using var client = s.Factory.CreateClient();
        var token = await VerifyPhoneAsync(s.Factory, client, Phone(phone));
        var response = await PostAsync(client, "/api/appointments", Booking(s.Doctor, s.Service, start, token), NewKey());
        return (response.Status, response.Status == HttpStatusCode.Created ? response.Body.RootElement.GetProperty("reference").GetString() : null);
    }

    private static async Task<(List<string> Slots, string Raw)> AvailabilityAsync(Seeded s, string date = Sunday)
    {
        using var client = s.Factory.CreateClient();
        var raw = await client.GetStringAsync($"/api/availability?doctorId={s.Doctor}&serviceId={s.Service}&date={date}", Ct);
        return ([.. JsonDocument.Parse(raw).RootElement.GetProperty("slots").EnumerateArray().Select(x => x.GetProperty("startAtUtc").GetString()!)], raw);
    }

    private async Task<long> WaitForLockWaitersAsync(int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        long waiting = 0;
        while (DateTime.UtcNow < deadline && (waiting = await ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'")) < count)
        {
            await Task.Delay(25, Ct);
        }

        return waiting;
    }

    private async Task AssertNoBlockRowsAsync()
    {
        Assert.Equal(0, await CountAsync("booking.calendar_blocks"));
        Assert.Equal(0, await CountAsync("booking.calendar_block_history"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM booking.calendar_entries WHERE kind = 'block'"));
    }

    [Fact]
    public async Task A_block_is_created_idempotently_hides_public_time_without_leaking_metadata_and_a_committed_release_restores_it()
    {
        await using var s = await SeedAsync();
        var key = NewKey();

        var created = await CreateBlock(s, "2030-01-06T10:00", "2030-01-06T11:00", key: key);
        var replay = await CreateBlock(s, "2030-01-06T10:00", "2030-01-06T11:00", key: key);
        var reused = await CreateBlock(s, "2030-01-06T11:00", "2030-01-06T11:30", key: key);
        var id = IdOf(created);
        var (blockedSlots, publicRaw) = await AvailabilityAsync(s);
        var list = await s.Admin.GetAsync($"{Blocks}?from={Sunday}&to={Sunday}");
        var booking = await BookAsync(s, "2030-01-06T08:30:00Z", 900);

        Assert.Equal(HttpStatusCode.Created, created.Status);
        AssertNoStore(created.Raw);
        var body = created.Body.RootElement;
        Assert.Equal("active", body.GetProperty("status").GetString());
        Assert.Equal("2030-01-06T08:00:00Z", body.GetProperty("startAtUtc").GetString());
        Assert.Equal("2030-01-06T09:00:00Z", body.GetProperty("endAtUtc").GetString());
        Assert.Equal("2030-01-06T10:00:00+02:00", body.GetProperty("calendarStartLocal").GetString());
        Assert.Equal("Africa/Cairo", body.GetProperty("timeZone").GetString());
        Assert.Equal(1, body.GetProperty("version").GetInt32());
        Assert.True(body.GetProperty("canRelease").GetBoolean());
        Assert.Equal(HttpStatusCode.Created, replay.Status);
        Assert.Equal("true", replay.Raw.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(id, IdOf(replay));
        AssertProblem(reused, HttpStatusCode.Conflict, "booking.idempotency_key_conflict");
        Assert.Equal(["2030-01-06T09:00:00Z", "2030-01-06T09:30:00Z"], blockedSlots);
        Assert.DoesNotContain(Reason, publicRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("block", publicRaw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(id.ToString(), publicRaw, StringComparison.OrdinalIgnoreCase);
        var item = Assert.Single(list.Body.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(Reason, item.GetProperty("reason").GetString());
        Assert.NotEqual(Guid.Empty, item.GetProperty("createdByStaffId").GetGuid());
        Assert.Equal(HttpStatusCode.Conflict, booking.Status); // booking through the block is refused by the constraint

        var released = await Release(s, id, 1);
        var again = await Release(s, id, 1);
        var replayAfterRelease = await CreateBlock(s, "2030-01-06T10:00", "2030-01-06T11:00", key: key); // lost response, then retried
        var stale = await Release(s, id, 7);
        var (freedSlots, _) = await AvailabilityAsync(s);
        var rebooked = await BookAsync(s, "2030-01-06T08:30:00Z", 901);

        Assert.Equal(HttpStatusCode.OK, released.Status);
        Assert.Equal("released", released.Body.RootElement.GetProperty("status").GetString());
        Assert.Equal(2, released.Body.RootElement.GetProperty("version").GetInt32());
        Assert.False(released.Raw.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.Equal("true", again.Raw.Headers.GetValues("Idempotent-Replayed").Single());
        AssertProblem(stale, HttpStatusCode.PreconditionFailed, "booking.block_version_mismatch");
        Assert.Equal(HttpStatusCode.Created, replayAfterRelease.Status);
        Assert.Equal("true", replayAfterRelease.Raw.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(id, IdOf(replayAfterRelease));
        Assert.Equal("released", replayAfterRelease.Body.RootElement.GetProperty("status").GetString()); // never re-occupies
        Assert.False(replayAfterRelease.Body.RootElement.GetProperty("canRelease").GetBoolean());
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM booking.calendar_entries WHERE kind = 'block' AND is_active"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.calendar_entries WHERE kind = 'block'"));
        Assert.Equal(2, await CountAsync("booking.calendar_block_history")); // one created + one released, no duplicates
        Assert.Contains("2030-01-06T08:00:00Z", freedSlots);
        Assert.Equal(HttpStatusCode.Created, rebooked.Status);
        Assert.Equal(["created", "released"], await QueryStringsAsync(await OpenConnectionAsync(), $"SELECT action FROM booking.calendar_block_history WHERE block_id = '{id}' ORDER BY action"));
        Assert.Equal(1, await CountAsync("booking.calendar_blocks")); // soft release keeps the row
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM booking.outbox_messages WHERE payload::text LIKE '%" + Reason + "%'"));
        Assert.Empty(await QueryStringsAsync(await OpenConnectionAsync(), "SELECT type FROM booking.outbox_messages WHERE type LIKE '%block%'"));
        Assert.DoesNotContain(s.Logs.Messages, m => m.Contains(Reason, StringComparison.Ordinal));
        Assert.Empty(await QueryStringsAsync(await OpenConnectionAsync(), "SELECT kind FROM clinic.doctor_schedule_exceptions")); // never a Clinic closure
    }

    [Fact]
    public async Task A_block_never_overlaps_an_occupying_appointment_including_completed_or_another_block_and_failures_write_nothing()
    {
        await using var s = await SeedAsync();
        var (_, confirmed) = await BookAsync(s, "2030-01-06T08:00:00Z", 910); // 10:00–10:30
        var (_, completed) = await BookAsync(s, "2030-01-06T08:30:00Z", 911); // 10:30–11:00
        var (_, cancelled) = await BookAsync(s, "2030-01-06T09:00:00Z", 912); // 11:00–11:30
        foreach (var (status, version) in new[] { ("checked_in", 1), ("in_progress", 2), ("completed", 3) })
        {
            Assert.Equal(HttpStatusCode.OK, (await s.Admin.SendAsync(HttpMethod.Post, $"/api/admin/appointments/{completed}/status",
                new { status, expectedVersion = version }, customize: r => r.Headers.Add("Idempotency-Key", NewKey()))).Status);
        }

        Assert.Equal(HttpStatusCode.OK, (await s.Admin.SendAsync(HttpMethod.Post, $"/api/admin/appointments/{cancelled}/cancel",
            new { expectedVersion = 1, reason = "Fictional" }, customize: r => r.Headers.Add("Idempotency-Key", NewKey()))).Status);

        AssertProblem(await CreateBlock(s, "2030-01-06T10:15", "2030-01-06T10:20"), HttpStatusCode.Conflict, "booking.slot_unavailable");
        AssertProblem(await CreateBlock(s, "2030-01-06T10:45", "2030-01-06T10:50"), HttpStatusCode.Conflict, "booking.slot_unavailable"); // completed still occupies
        await AssertNoBlockRowsAsync();

        var overCancelled = await CreateBlock(s, "2030-01-06T11:00", "2030-01-06T11:30"); // released capacity is blockable
        var adjacent = await CreateBlock(s, "2030-01-06T11:30", "2030-01-06T12:00");     // half-open: touching is fine
        var overlapBlock = await CreateBlock(s, "2030-01-06T11:15", "2030-01-06T11:45");
        var appointments = await s.Admin.GetAsync($"/api/admin/appointments?from={Sunday}&to={Sunday}");

        Assert.Equal(HttpStatusCode.Created, overCancelled.Status);
        Assert.Equal(HttpStatusCode.Created, adjacent.Status);
        AssertProblem(overlapBlock, HttpStatusCode.Conflict, "booking.slot_unavailable");
        Assert.Equal(2, await CountAsync("booking.calendar_blocks"));
        Assert.Equal(2, await CountAsync("booking.calendar_block_history"));
        Assert.Equal(3, appointments.Body.RootElement.GetProperty("items").GetArrayLength()); // blocks never appear as appointments
        Assert.Equal(["cancelled", "completed", "confirmed"], await QueryStringsAsync(await OpenConnectionAsync(), "SELECT status FROM booking.appointments ORDER BY status"));
        Assert.NotNull(confirmed);
    }

    [Fact]
    public async Task An_in_flight_block_wins_against_a_concurrent_booking_which_waits_and_gets_409()
    {
        var holding = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<ICalendarBlockObserver>(new HoldingObserver("create", holding, release))));

        var block = CreateBlock(s, "2030-01-06T10:00", "2030-01-06T10:30");
        await holding.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct); // block row inserted, not committed
        var booking = BookAsync(s, "2030-01-06T08:00:00Z", 920);
        Assert.True(await WaitForLockWaitersAsync(1) >= 1, "the booking insert did not wait for the uncommitted block");
        release.SetResult();

        Assert.Equal(HttpStatusCode.Created, (await block).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await booking).Status);
        Assert.Equal(0, await CountAsync("booking.appointments"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.calendar_entries WHERE is_active"));
    }

    [Theory]
    [InlineData(true, HttpStatusCode.Conflict)]
    [InlineData(false, HttpStatusCode.Created)]
    public async Task A_block_waits_for_a_concurrently_inserted_booking_and_loses_only_if_it_commits(bool commit, HttpStatusCode expected)
    {
        await using var s = await SeedAsync();
        await using var connection = await OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var insert = new NpgsqlCommand(
            "INSERT INTO booking.calendar_entries VALUES (@id, @d, 'appointment', '2030-01-06T08:00Z', '2030-01-06T08:30Z', true, now(), now())", connection, transaction))
        {
            insert.Parameters.AddWithValue("id", Guid.CreateVersion7());
            insert.Parameters.AddWithValue("d", s.Doctor);
            await insert.ExecuteNonQueryAsync(Ct);
        }

        var block = CreateBlock(s, "2030-01-06T10:15", "2030-01-06T10:45");
        Assert.True(await WaitForLockWaitersAsync(1) >= 1, "the block insert did not wait for the uncommitted booking");
        if (commit)
        {
            await transaction.CommitAsync(Ct);
        }
        else
        {
            await transaction.RollbackAsync(Ct);
        }

        var response = await block;
        Assert.Equal(expected, response.Status);
        Assert.Equal(commit ? 0 : 1, await CountAsync("booking.calendar_blocks"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.calendar_entries WHERE is_active")); // exactly one winner
    }

    [Fact]
    public async Task Concurrent_releases_write_one_history_row_and_capacity_returns_only_after_commit()
    {
        var holding = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<ICalendarBlockObserver>(new HoldingObserver("release", holding, release))));
        var id = IdOf(await CreateBlock(s, "2030-01-06T10:00", "2030-01-06T10:30"));

        var first = Release(s, id, 1);
        await holding.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct); // entry deactivated, not committed
        var (whileReleasing, _) = await AvailabilityAsync(s);
        var second = Release(s, id, 1);
        Assert.True(await WaitForLockWaitersAsync(1) >= 1, "the twin release did not wait for the row lock");
        release.SetResult();
        var (a, b) = (await first, await second);
        var (afterCommit, _) = await AvailabilityAsync(s);

        Assert.DoesNotContain("2030-01-06T08:00:00Z", whileReleasing);
        Assert.Contains("2030-01-06T08:00:00Z", afterCommit);
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK], new[] { a.Status, b.Status });
        Assert.False(a.Raw.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal("true", b.Raw.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.calendar_block_history WHERE action = 'released'"));
    }

    [Fact]
    public async Task A_failure_before_commit_rolls_back_the_entry_metadata_and_history_and_a_failed_release_keeps_the_block()
    {
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<ICalendarBlockObserver>(new ThrowingObserver())));

        var create = await CreateBlock(s, "2030-01-06T10:00", "2030-01-06T10:30");

        Assert.Equal(HttpStatusCode.InternalServerError, create.Status);
        await AssertNoBlockRowsAsync();
        Assert.Contains("2030-01-06T08:00:00Z", (await AvailabilityAsync(s)).Slots);
    }

    [Fact]
    public async Task Duplicate_create_keys_sent_concurrently_produce_one_block()
    {
        await using var s = await SeedAsync();
        var key = NewKey();

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => CreateBlock(s, "2030-01-06T10:00", "2030-01-06T10:30", key: key)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.Status));
        Assert.Single(responses.Select(IdOf).Distinct());
        Assert.Equal(1, await CountAsync("booking.calendar_blocks"));
        Assert.Equal(1, await CountAsync("booking.calendar_block_history"));
    }

    [Fact]
    public async Task Cross_midnight_blocks_are_listed_on_every_local_day_they_touch_and_released_ones_only_on_request()
    {
        await using var s = await SeedAsync();
        var night = IdOf(await CreateBlock(s, "2030-01-06T23:00", "2030-01-07T01:00")); // 21:00Z–23:00Z
        var released = IdOf(await CreateBlock(s, "2030-01-07T09:00", "2030-01-07T09:30"));
        Assert.Equal(HttpStatusCode.OK, (await Release(s, released, 1)).Status);

        var saturday = await s.Admin.GetAsync($"{Blocks}?from=2030-01-05&to=2030-01-05");
        var monday = await s.Admin.GetAsync($"{Blocks}?from=2030-01-07&to=2030-01-07");
        var withReleased = await s.Admin.GetAsync($"{Blocks}?from=2030-01-07&to=2030-01-07&includeReleased=true");

        Assert.Empty(saturday.Body.RootElement.GetProperty("items").EnumerateArray());
        var item = Assert.Single(monday.Body.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(night, item.GetProperty("id").GetGuid());
        Assert.Equal("2030-01-06", item.GetProperty("calendarDate").GetString());
        Assert.Equal("2030-01-06T23:00:00+02:00", item.GetProperty("calendarStartLocal").GetString());
        Assert.Equal("2030-01-07T01:00:00+02:00", item.GetProperty("calendarEndLocal").GetString());
        Assert.Equal([night, released], withReleased.Body.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        Assert.False(withReleased.Body.RootElement.GetProperty("items")[1].GetProperty("canRelease").GetBoolean());
    }

    [Fact]
    public async Task Daylight_saving_gaps_and_repeats_fail_closed_and_offsets_follow_the_clinic_zone()
    {
        await using var s = await SeedAsync();
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo");
        var gap = FirstLocal(zone, zone.IsInvalidTime);
        var repeat = FirstLocal(zone, zone.IsAmbiguousTime);

        AssertProblem(await CreateBlock(s, gap, Plus(gap, 180)), HttpStatusCode.BadRequest, "booking.invalid_block_request");
        AssertProblem(await CreateBlock(s, repeat, Plus(repeat, 180)), HttpStatusCode.BadRequest, "booking.invalid_block_request");
        var summer = await CreateBlock(s, "2030-07-07T10:00", "2030-07-07T11:00");

        Assert.Equal("2030-07-07T07:00:00Z", summer.Body.RootElement.GetProperty("startAtUtc").GetString()); // UTC+3 in summer
        Assert.Equal("2030-07-07T10:00:00+03:00", summer.Body.RootElement.GetProperty("calendarStartLocal").GetString());
    }

    [Theory]
    [InlineData("{\"start\":\"2030-01-06T10:00\",\"end\":\"2030-01-06T11:00\",\"reason\":\"x\"}", "doctorId")]
    [InlineData("{\"doctorId\":\"@doctor\",\"start\":\"2030-01-06 10:00\",\"end\":\"2030-01-06T11:00\",\"reason\":\"x\"}", "start")]
    [InlineData("{\"doctorId\":\"@doctor\",\"start\":\"2030-02-30T10:00\",\"end\":\"2030-01-06T11:00\",\"reason\":\"x\"}", "start")]
    [InlineData("{\"doctorId\":\"@doctor\",\"start\":\"2030-01-06T10:00\",\"end\":\"2030-01-06T10:00\",\"reason\":\"x\"}", "end")]
    [InlineData("{\"doctorId\":\"@doctor\",\"start\":\"2030-01-06T10:00\",\"end\":\"2030-02-07T10:00\",\"reason\":\"x\"}", "end")]
    [InlineData("{\"doctorId\":\"@doctor\",\"start\":\"2030-01-06T10:00\",\"end\":\"2101-01-01T10:00\",\"reason\":\"x\"}", "end")]
    [InlineData("{\"doctorId\":\"@doctor\",\"start\":\"2030-01-06T10:00\",\"end\":\"2030-01-06T11:00\",\"reason\":\"   \"}", "reason")]
    [InlineData("{\"doctorId\":\"@doctor\",\"start\":\"2030-01-06T10:00\",\"end\":\"2030-01-06T11:00\",\"reason\":\"a\\u0007b\"}", "reason")]
    public async Task Invalid_create_fields_are_400_with_field_errors_and_nothing_written(string json, string field)
    {
        await using var s = await SeedAsync();

        var response = await s.Admin.SendAsync(HttpMethod.Post, Blocks, customize: r =>
        {
            r.Content = new StringContent(json.Replace("@doctor", s.Doctor.ToString(), StringComparison.Ordinal), System.Text.Encoding.UTF8, "application/json");
            r.Headers.Add("Idempotency-Key", NewKey());
        });

        AssertProblem(response, HttpStatusCode.BadRequest, "booking.invalid_block_request");
        Assert.True(response.Body.RootElement.GetProperty("errors").TryGetProperty(field, out _), response.Body.RootElement.ToString());
        await AssertNoBlockRowsAsync();
    }

    [Fact]
    public async Task Missing_keys_past_starts_unknown_doctors_long_reasons_and_bad_ids_are_refused()
    {
        await using var s = await SeedAsync();

        var noKey = await s.Admin.SendAsync(HttpMethod.Post, Blocks, new { doctorId = s.Doctor, start = "2030-01-06T10:00", end = "2030-01-06T11:00", reason = Reason });
        var past = await CreateBlock(s, "2030-01-05T11:00", "2030-01-05T13:00"); // started before 12:00 local "now"
        var unknown = await CreateBlock(s, "2030-01-06T10:00", "2030-01-06T11:00", doctor: Guid.CreateVersion7());
        var tooLong = await CreateBlock(s, "2030-01-06T10:00", "2030-01-06T11:00", reason: new string('x', 501));
        var badId = await Release(s, Guid.Empty, 1);
        var missing = await Release(s, Guid.CreateVersion7(), 1);
        var badList = await s.Admin.GetAsync($"{Blocks}?from=2030-01-01&to=2030-03-01");

        AssertProblem(noKey, HttpStatusCode.BadRequest, "booking.idempotency_key_required");
        AssertProblem(past, (HttpStatusCode)422, "booking.block_start_in_past");
        AssertProblem(unknown, HttpStatusCode.NotFound, "booking.doctor_not_found");
        AssertProblem(tooLong, HttpStatusCode.BadRequest, "booking.invalid_block_request");
        AssertProblem(badId, HttpStatusCode.NotFound, "booking.block_not_found");
        AssertProblem(missing, HttpStatusCode.NotFound, "booking.block_not_found");
        AssertProblem(badList, HttpStatusCode.BadRequest, "booking.invalid_block_request");
        await AssertNoBlockRowsAsync();
    }

    [Fact]
    public async Task An_ended_block_is_read_only_history()
    {
        var clock = new ManualTimeProvider(Now);
        await using var s = await SeedAsync(clock: clock);
        var id = IdOf(await CreateBlock(s, "2030-01-06T10:00", "2030-01-06T10:30"));
        clock.Advance(TimeSpan.FromDays(1)); // Sunday 12:00 local: the block has ended (and the 8 h session too)
        using var admin = await SignedInAsync(s.Factory);

        var refused = await admin.SendAsync(HttpMethod.Post, $"{Blocks}/{id}/release", new { expectedVersion = 1 });
        var list = await admin.GetAsync($"{Blocks}?from={Sunday}&to={Sunday}");

        AssertProblem(refused, HttpStatusCode.Conflict, "booking.block_not_releasable");
        Assert.False(list.Body.RootElement.GetProperty("items")[0].GetProperty("canRelease").GetBoolean());
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.calendar_entries WHERE is_active AND kind = 'block'"));
    }

    [Fact]
    public async Task Blocks_are_not_bookings_for_Clinic_changes_and_Clinic_closures_still_work()
    {
        await using var s = await SeedAsync();
        Assert.Equal(HttpStatusCode.Created, (await CreateBlock(s, "2030-01-06T10:00", "2030-01-06T10:30")).Status);

        var closure = await s.Admin.SendAsync(HttpMethod.Post, $"/api/admin/doctors/{s.Doctor}/closures", new { date = Sunday, start = "11:00", end = "12:00" },
            customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        var (slots, _) = await AvailabilityAsync(s);
        var deactivate = await s.Admin.SendAsync(HttpMethod.Post, $"/api/admin/doctors/{s.Doctor}/deactivate", new { expectedVersion = 1 });

        Assert.Equal(HttpStatusCode.Created, closure.Status);
        Assert.Equal(["2030-01-06T08:30:00Z"], slots); // 10:00 blocked, 11:00–12:00 closed
        Assert.Equal(HttpStatusCode.OK, deactivate.Status); // a block is not a booking: no booking-impact refusal
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.calendar_blocks WHERE released_at_utc IS NULL"));
    }

    private static string FirstLocal(TimeZoneInfo zone, Func<DateTime, bool> predicate)
    {
        for (var t = new DateTime(2030, 1, 6, 0, 0, 0, DateTimeKind.Unspecified); t.Year < 2032; t = t.AddMinutes(30))
        {
            if (predicate(t))
            {
                return t.ToString("yyyy-MM-dd'T'HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        throw new InvalidOperationException("The clinic test zone has no DST transition in range.");
    }

    private static string Plus(string local, int minutes) =>
        DateTime.ParseExact(local, "yyyy-MM-dd'T'HH:mm", System.Globalization.CultureInfo.InvariantCulture).AddMinutes(minutes)
            .ToString("yyyy-MM-dd'T'HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    private sealed class HoldingObserver(string operation, TaskCompletionSource holding, TaskCompletionSource release) : ICalendarBlockObserver
    {
        public async Task BeforeCommitAsync(string op, int attempt, CancellationToken cancellationToken)
        {
            if (op != operation || holding.Task.IsCompleted)
            {
                return;
            }

            holding.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class ThrowingObserver : ICalendarBlockObserver
    {
        public Task BeforeCommitAsync(string operation, int attempt, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("forced failure");
    }
}
