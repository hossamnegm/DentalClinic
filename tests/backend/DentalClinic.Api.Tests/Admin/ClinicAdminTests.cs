using System.Net;
using System.Text.Json;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Contracts;
using DentalClinic.Modules.Booking.Features.CreateAppointment;
using DentalClinic.Modules.Clinic.Features.Admin;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>
/// MVP-007 staff clinic configuration on real PostgreSQL. "Now" is Saturday 2030-01-05 12:00 Cairo; the seeded doctor
/// works Sunday 10:00–12:00 with a 30-minute service; Sunday 10:00 Cairo = 08:00Z.
/// </summary>
public sealed class ClinicAdminTests(PostgresDatabaseFixture database) : AdminTestBase(database)
{
    private const string SundayTen = "2030-01-06T08:00:00Z";

    private sealed record Seeded(ApiFactory Factory, AdminBrowser Admin, Guid Doctor, Guid Service) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private async Task<Seeded> SeedAsync(Action<IServiceCollection>? configure = null, int buffer = 0)
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(duration: 30, buffer: buffer, weekday: 0, start: "10:00", end: "12:00");
        var factory = DevFactory(configure: configure);
        await ProvisionAsync(factory);
        return new Seeded(factory, await SignedInAsync(factory), doctor, service);
    }

    private static Task<AdminResponse> Send(AdminBrowser admin, HttpMethod method, string path, object? body = null, string? key = null) =>
        admin.SendAsync(method, path, body, customize: key is null ? null : r => r.Headers.Add("Idempotency-Key", key));

    private static Task<AdminResponse> Create(AdminBrowser admin, string path, object body, string? key = null) =>
        Send(admin, HttpMethod.Post, path, body, key ?? NewKey());

    private async Task<(HttpStatusCode Status, string? Reference)> BookAsync(ApiFactory factory, Guid doctor, Guid service, string start, int phone)
    {
        using var client = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, client, Phone(phone));
        var response = await PostAsync(client, "/api/appointments", Booking(doctor, service, start, token), NewKey());
        return (response.Status, response.Status == HttpStatusCode.Created ? response.Body.RootElement.GetProperty("reference").GetString() : null);
    }

    private async Task<int> VersionOf(string table, Guid id) =>
        (int)await ScalarAsync($"SELECT version FROM clinic.{table} WHERE id = '{id}'");

    private async Task<List<string>> PublicNamesAsync(ApiFactory factory, string path)
    {
        using var client = factory.CreateClient();
        var json = JsonDocument.Parse(await client.GetStringAsync(path, Ct));
        return [.. json.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!)];
    }

    private static void AssertProblem(AdminResponse r, HttpStatusCode status, string code)
    {
        Assert.True(r.Status == status, $"expected {(int)status} {code}, got {(int)r.Status} {r.Body.RootElement}");
        Assert.Equal(code, r.Code);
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

    [Fact]
    public async Task Doctors_are_created_renamed_and_toggled_with_versions_idempotency_audit_and_public_catalog_effect()
    {
        await using var s = await SeedAsync();
        var key = NewKey();

        var created = await Create(s.Admin, "/api/admin/doctors", new { name = "  Dr. Fictional  " }, key);
        var replay = await Create(s.Admin, "/api/admin/doctors", new { name = "  Dr. Fictional  " }, key);
        var reused = await Create(s.Admin, "/api/admin/doctors", new { name = "Someone Else" }, key);
        var id = created.Body.RootElement.GetProperty("id").GetGuid();
        var renamed = await Send(s.Admin, HttpMethod.Put, $"/api/admin/doctors/{id}", new { name = "Dr. Renamed", expectedVersion = 1 });
        var stale = await Send(s.Admin, HttpMethod.Put, $"/api/admin/doctors/{id}", new { name = "Lost update", expectedVersion = 1 });
        var off = await Send(s.Admin, HttpMethod.Post, $"/api/admin/doctors/{id}/deactivate", new { expectedVersion = 2 });
        var publicWhileOff = await PublicNamesAsync(s.Factory, "/api/doctors");
        var on = await Send(s.Admin, HttpMethod.Post, $"/api/admin/doctors/{id}/activate", new { expectedVersion = 3 });

        Assert.Equal(HttpStatusCode.Created, created.Status);
        Assert.Equal("Dr. Fictional", created.Body.RootElement.GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.Created, replay.Status);
        Assert.Equal("true", replay.Raw.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(id, replay.Body.RootElement.GetProperty("id").GetGuid());
        AssertProblem(reused, HttpStatusCode.Conflict, "clinic.idempotency_key_conflict");
        Assert.Equal(2, renamed.Body.RootElement.GetProperty("version").GetInt32());
        AssertProblem(stale, HttpStatusCode.PreconditionFailed, "clinic.version_mismatch");
        Assert.False(off.Body.RootElement.GetProperty("isActive").GetBoolean());
        Assert.DoesNotContain("Dr. Renamed", publicWhileOff);
        Assert.Equal(HttpStatusCode.OK, on.Status);
        Assert.Contains("Dr. Renamed", await PublicNamesAsync(s.Factory, "/api/doctors"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM clinic.doctors WHERE name = 'Dr. Renamed' AND version = 4"));
        Assert.Equal(["activated", "created", "deactivated", "updated"], await QueryStringsAsync(await OpenConnectionAsync(),
            $"SELECT a.change FROM clinic.configuration_audit a JOIN identity_access.staff_accounts s ON s.id = a.staff_account_id WHERE s.username = 'owner.test' AND a.entity_id = '{id}' ORDER BY a.change"));
    }

    [Theory]
    [InlineData("{\"name\":\"\",\"durationMinutes\":30,\"bufferMinutes\":0}", "name")]
    [InlineData("{\"name\":\"X\",\"durationMinutes\":0,\"bufferMinutes\":0}", "durationMinutes")]
    [InlineData("{\"name\":\"X\",\"durationMinutes\":721,\"bufferMinutes\":0}", "durationMinutes")]
    [InlineData("{\"name\":\"X\",\"durationMinutes\":30,\"bufferMinutes\":-1}", "bufferMinutes")]
    [InlineData("{\"name\":\"X\",\"durationMinutes\":30,\"bufferMinutes\":0,\"price\":1.234}", "price")]
    [InlineData("{\"name\":\"X\",\"durationMinutes\":30,\"bufferMinutes\":0,\"price\":-1}", "price")]
    public async Task Invalid_service_fields_are_400_with_field_errors_and_nothing_written(string json, string field)
    {
        await using var s = await SeedAsync();

        var response = await s.Admin.SendAsync(HttpMethod.Post, "/api/admin/services", customize: r =>
        {
            r.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            r.Headers.Add("Idempotency-Key", NewKey());
        });

        AssertProblem(response, HttpStatusCode.BadRequest, "clinic.invalid_request");
        Assert.True(response.Body.RootElement.GetProperty("errors").TryGetProperty(field, out _));
        Assert.Equal(1, await CountAsync("clinic.services"));
        Assert.Equal(0, await CountAsync("clinic.configuration_audit"));
    }

    [Fact]
    public async Task Changing_service_length_keeps_booked_snapshots_reports_them_and_applies_to_new_bookings()
    {
        await using var s = await SeedAsync();
        var (_, reference) = await BookAsync(s.Factory, s.Doctor, s.Service, SundayTen, 800);

        var updated = await Send(s.Admin, HttpMethod.Put, $"/api/admin/services/{s.Service}",
            new { name = "Checkup (fictional)", durationMinutes = 45, bufferMinutes = 15, price = 100.5, expectedVersion = 1 });

        Assert.Equal(HttpStatusCode.OK, updated.Status);
        Assert.Equal(1, updated.Body.RootElement.GetProperty("upcomingAppointmentsWithOtherLength").GetInt32());
        Assert.Equal(45, updated.Body.RootElement.GetProperty("service").GetProperty("durationMinutes").GetInt32());
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM booking.appointments WHERE reference = '{reference}' AND duration_minutes = 30 AND buffer_minutes = 0"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM clinic.services WHERE duration_minutes = 45 AND buffer_minutes = 15 AND price = 100.50 AND version = 2"));
        using var client = s.Factory.CreateClient();
        var json = await client.GetStringAsync("/api/services", Ct);
        Assert.Contains("\"durationMinutes\":45", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deactivating_doctor_or_service_or_unassigning_is_refused_while_upcoming_bookings_depend_on_it()
    {
        await using var s = await SeedAsync();
        var (_, reference) = await BookAsync(s.Factory, s.Doctor, s.Service, SundayTen, 801);

        var doctorOff = await Send(s.Admin, HttpMethod.Post, $"/api/admin/doctors/{s.Doctor}/deactivate", new { expectedVersion = 1 });
        var serviceOff = await Send(s.Admin, HttpMethod.Post, $"/api/admin/services/{s.Service}/deactivate", new { expectedVersion = 1 });
        var unassign = await Send(s.Admin, HttpMethod.Delete, $"/api/admin/doctors/{s.Doctor}/services/{s.Service}");

        foreach (var r in new[] { doctorOff, serviceOff, unassign })
        {
            AssertProblem(r, HttpStatusCode.Conflict, "clinic.change_affects_bookings");
            Assert.Equal(1, r.Body.RootElement.GetProperty("affectedAppointments").GetInt32());
            Assert.Equal([reference], r.Body.RootElement.GetProperty("references").EnumerateArray().Select(x => x.GetString()));
            Assert.DoesNotContain(Phone(801), r.Body.RootElement.GetRawText(), StringComparison.Ordinal);
        }

        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM clinic.doctors WHERE is_active AND version = 1"));
        Assert.Equal(1, await CountAsync("clinic.doctor_services"));
        Assert.Equal(0, await CountAsync("clinic.configuration_audit"));

        // Resolve the booking first (lifecycle cancel), then the change is allowed.
        var cancel = await s.Admin.SendAsync(HttpMethod.Post, $"/api/admin/appointments/{reference}/cancel", new { expectedVersion = 1, reason = "Fictional: doctor leaves" },
            customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        Assert.Equal(HttpStatusCode.OK, cancel.Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(s.Admin, HttpMethod.Post, $"/api/admin/doctors/{s.Doctor}/deactivate", new { expectedVersion = 1 })).Status);
    }

    private static Task<AdminResponse> LifecycleAsync(AdminBrowser admin, string reference, string action, object body) =>
        admin.SendAsync(HttpMethod.Post, $"/api/admin/appointments/{reference}/{action}", body, customize: r => r.Headers.Add("Idempotency-Key", NewKey()));

    [Fact]
    public async Task A_future_appointment_marked_completed_still_occupies_its_slot_and_blocks_every_invalidating_change()
    {
        await using var s = await SeedAsync();
        var (_, completed) = await BookAsync(s.Factory, s.Doctor, s.Service, SundayTen, 820);          // 10:00–10:30
        var (_, cancelled) = await BookAsync(s.Factory, s.Doctor, s.Service, "2030-01-06T09:00:00Z", 821); // 11:00–11:30
        Assert.Equal(HttpStatusCode.OK, (await LifecycleAsync(s.Admin, completed!, "status", new { status = "checked_in", expectedVersion = 1 })).Status);
        Assert.Equal(HttpStatusCode.OK, (await LifecycleAsync(s.Admin, completed!, "status", new { status = "in_progress", expectedVersion = 2 })).Status);
        Assert.Equal(HttpStatusCode.OK, (await LifecycleAsync(s.Admin, completed!, "status", new { status = "completed", expectedVersion = 3 })).Status);
        Assert.Equal(HttpStatusCode.OK, (await LifecycleAsync(s.Admin, cancelled!, "cancel", new { expectedVersion = 1, reason = "Fictional" })).Status);
        var hours = (await QueryStringsAsync(await OpenConnectionAsync(), "SELECT id::text FROM clinic.doctor_working_hours"))[0];

        var attempts = new[]
        {
            await Send(s.Admin, HttpMethod.Post, $"/api/admin/doctors/{s.Doctor}/deactivate", new { expectedVersion = 1 }),
            await Send(s.Admin, HttpMethod.Post, $"/api/admin/services/{s.Service}/deactivate", new { expectedVersion = 1 }),
            await Send(s.Admin, HttpMethod.Delete, $"/api/admin/doctors/{s.Doctor}/services/{s.Service}"),
            await Send(s.Admin, HttpMethod.Delete, $"/api/admin/doctors/{s.Doctor}/working-hours/{hours}?expectedVersion=1"),
            await Create(s.Admin, $"/api/admin/doctors/{s.Doctor}/closures", new { date = "2030-01-06", start = "10:00", end = "10:15" }),
            await Create(s.Admin, $"/api/admin/doctors/{s.Doctor}/closures", new { date = "2030-01-06" }),
        };
        // The cancelled appointment released its interval: a closure over it alone is allowed.
        var overCancelled = await Create(s.Admin, $"/api/admin/doctors/{s.Doctor}/closures", new { date = "2030-01-06", start = "11:00", end = "11:30" });

        Assert.All(attempts, r =>
        {
            AssertProblem(r, HttpStatusCode.Conflict, "clinic.change_affects_bookings");
            Assert.Equal([completed], r.Body.RootElement.GetProperty("references").EnumerateArray().Select(x => x.GetString()));
        });
        Assert.Equal(HttpStatusCode.Created, overCancelled.Status);
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM booking.appointments a JOIN booking.calendar_entries c ON c.id = a.calendar_entry_id WHERE a.reference = '{completed}' AND a.status = 'completed' AND c.is_active"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM clinic.doctors WHERE is_active AND version = 1"));
        Assert.Equal(1, await CountAsync("clinic.doctor_working_hours"));
    }

    [Fact]
    public async Task The_incompatible_count_follows_each_bookings_snapshot_across_30_45_30_and_matching_bookings_stay_reschedulable()
    {
        await using var s = await SeedAsync();
        var (_, thirty) = await BookAsync(s.Factory, s.Doctor, s.Service, SundayTen, 830); // booked at 30 min

        async Task<int> UpdateAsync(int duration, int version, string name = "Checkup")
        {
            var r = await Send(s.Admin, HttpMethod.Put, $"/api/admin/services/{s.Service}", new { name, durationMinutes = duration, bufferMinutes = 0, expectedVersion = version });
            Assert.Equal(HttpStatusCode.OK, r.Status);
            return r.Body.RootElement.GetProperty("upcomingAppointmentsWithOtherLength").GetInt32();
        }

        var to45 = await UpdateAsync(45, 1);                                                       // 30-min booking now differs
        var (_, fortyFive) = await BookAsync(s.Factory, s.Doctor, s.Service, "2030-01-06T09:00:00Z", 831); // booked at 45 min
        var back30 = await UpdateAsync(30, 2);                                                     // only the 45-min booking differs
        var renameOnly = await UpdateAsync(30, 3, "Checkup (renamed)");                           // length unchanged: same truth
        var options = await s.Admin.GetAsync($"/api/admin/appointments/{thirty}/reschedule-options?date=2030-01-06");
        var blocked = await s.Admin.GetAsync($"/api/admin/appointments/{fortyFive}/reschedule-options?date=2030-01-06");

        Assert.Equal(1, to45);
        Assert.Equal(1, back30);
        Assert.Equal(1, renameOnly);
        Assert.Equal(HttpStatusCode.OK, options.Status); // snapshot matches the current service: still movable
        AssertProblem(new AdminResponse(blocked.Status, blocked.Body, blocked.Raw), HttpStatusCode.Conflict, "booking.service_duration_changed");
        Assert.Equal(2, await ScalarAsync("SELECT count(*) FROM booking.appointments WHERE duration_minutes IN (30, 45)"));
    }

    [Fact]
    public async Task Assignments_are_idempotent_and_inactive_rows_never_become_publicly_bookable()
    {
        await using var s = await SeedAsync();
        var doctor2 = (await Create(s.Admin, "/api/admin/doctors", new { name = "Dr. Second" })).Body.RootElement.GetProperty("id").GetGuid();
        var service2 = (await Create(s.Admin, "/api/admin/services", new { name = "Cleaning (fictional)", durationMinutes = 45, bufferMinutes = 0 })).Body.RootElement.GetProperty("id").GetGuid();

        var first = await Send(s.Admin, HttpMethod.Put, $"/api/admin/doctors/{doctor2}/services/{service2}");
        var again = await Send(s.Admin, HttpMethod.Put, $"/api/admin/doctors/{doctor2}/services/{service2}");
        var unknown = await Send(s.Admin, HttpMethod.Put, $"/api/admin/doctors/{doctor2}/services/{Guid.NewGuid()}");
        Assert.Contains("Cleaning (fictional)", await PublicNamesAsync(s.Factory, "/api/services"));
        await Send(s.Admin, HttpMethod.Post, $"/api/admin/services/{service2}/deactivate", new { expectedVersion = 1 });
        var publicAfter = await PublicNamesAsync(s.Factory, "/api/services");
        var removed = await Send(s.Admin, HttpMethod.Delete, $"/api/admin/doctors/{doctor2}/services/{service2}");
        var removedAgain = await Send(s.Admin, HttpMethod.Delete, $"/api/admin/doctors/{doctor2}/services/{service2}");

        Assert.Equal([service2], first.Body.RootElement.GetProperty("serviceIds").EnumerateArray().Select(x => x.GetGuid()));
        Assert.Equal(HttpStatusCode.OK, again.Status);
        AssertProblem(unknown, HttpStatusCode.NotFound, "clinic.service_not_found");
        Assert.DoesNotContain("Cleaning (fictional)", publicAfter); // linked but inactive → not offered
        Assert.Empty(removed.Body.RootElement.GetProperty("serviceIds").EnumerateArray());
        Assert.Equal(HttpStatusCode.OK, removedAgain.Status);
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM clinic.configuration_audit WHERE entity_type = 'doctor_service' AND change = 'assigned' AND doctor_id = '{doctor2}'"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM clinic.configuration_audit WHERE entity_type = 'doctor_service' AND change = 'unassigned' AND doctor_id = '{doctor2}'"));
    }

    [Fact]
    public async Task Working_hours_support_split_shifts_reject_overlaps_and_never_break_an_upcoming_booking()
    {
        await using var s = await SeedAsync();
        await BookAsync(s.Factory, s.Doctor, s.Service, SundayTen, 802);
        var morning = (await QueryStringsAsync(await OpenConnectionAsync(), "SELECT id::text FROM clinic.doctor_working_hours"))[0];

        var afternoon = await Create(s.Admin, $"/api/admin/doctors/{s.Doctor}/working-hours", new { weekday = 0, start = "14:00", end = "17:00" });
        var overlap = await Create(s.Admin, $"/api/admin/doctors/{s.Doctor}/working-hours", new { weekday = 0, start = "16:00", end = "18:00" });
        var shrink = await Send(s.Admin, HttpMethod.Put, $"/api/admin/doctors/{s.Doctor}/working-hours/{morning}", new { weekday = 0, start = "10:30", end = "12:00", expectedVersion = 1 });
        var widen = await Send(s.Admin, HttpMethod.Put, $"/api/admin/doctors/{s.Doctor}/working-hours/{morning}", new { weekday = 0, start = "09:00", end = "12:00", expectedVersion = 1 });
        var deleteBooked = await Send(s.Admin, HttpMethod.Delete, $"/api/admin/doctors/{s.Doctor}/working-hours/{morning}?expectedVersion=2");
        var afternoonId = afternoon.Body.RootElement.GetProperty("id").GetGuid();
        var slots = await SlotsAsync(s.Factory, s.Doctor, s.Service, "2030-01-06");
        var deleteFree = await Send(s.Admin, HttpMethod.Delete, $"/api/admin/doctors/{s.Doctor}/working-hours/{afternoonId}?expectedVersion=1");
        var invalid = await Create(s.Admin, $"/api/admin/doctors/{s.Doctor}/working-hours", new { weekday = 7, start = "18:00", end = "17:00" });

        Assert.Equal(HttpStatusCode.Created, afternoon.Status);
        AssertProblem(overlap, HttpStatusCode.Conflict, "clinic.working_hours_overlap");
        AssertProblem(shrink, HttpStatusCode.Conflict, "clinic.change_affects_bookings");
        Assert.Equal(HttpStatusCode.OK, widen.Status);
        AssertProblem(deleteBooked, HttpStatusCode.Conflict, "clinic.change_affects_bookings");
        Assert.Contains("2030-01-06T12:00:00Z", slots); // 14:00 Cairo: the split shift is bookable
        Assert.Contains("2030-01-06T07:00:00Z", slots); // 09:00 Cairo after widening
        Assert.Equal(HttpStatusCode.NoContent, deleteFree.Status);
        AssertProblem(invalid, HttpStatusCode.BadRequest, "clinic.invalid_request");
        Assert.Equal(["09:00:00-12:00:00"], await QueryStringsAsync(await OpenConnectionAsync(), "SELECT start_local_time::text || '-' || end_local_time::text FROM clinic.doctor_working_hours"));
    }

    [Fact]
    public async Task Two_concurrent_overlapping_working_hour_writers_yield_exactly_one_interval()
    {
        await using var s = await SeedAsync();

        var results = await Task.WhenAll(
            Create(s.Admin, $"/api/admin/doctors/{s.Doctor}/working-hours", new { weekday = 3, start = "09:00", end = "13:00" }),
            Create(s.Admin, $"/api/admin/doctors/{s.Doctor}/working-hours", new { weekday = 3, start = "12:00", end = "16:00" }));

        Assert.Equal(1, results.Count(r => r.Status == HttpStatusCode.Created));
        AssertProblem(results.Single(r => r.Status != HttpStatusCode.Created), HttpStatusCode.Conflict, "clinic.working_hours_overlap");
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM clinic.doctor_working_hours WHERE weekday = 3"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM clinic.configuration_audit WHERE entity_type = 'working_hours'"));
    }

    [Fact]
    public async Task Closures_full_and_partial_reject_overlaps_protect_bookings_and_close_availability()
    {
        await using var s = await SeedAsync();
        await BookAsync(s.Factory, s.Doctor, s.Service, SundayTen, 803); // 10:00–10:30 Cairo

        var partial = await Create(s.Admin, $"/api/admin/doctors/{s.Doctor}/closures", new { date = "2030-01-06", start = "11:00", end = "11:30", note = "Fictional meeting" });
        var overlapping = await Create(s.Admin, $"/api/admin/doctors/{s.Doctor}/closures", new { date = "2030-01-06", start = "11:15", end = "12:00" });
        var coversBooking = await Create(s.Admin, $"/api/admin/doctors/{s.Doctor}/closures", new { date = "2030-01-06", start = "10:15", end = "10:45" });
        var fullDay = await Create(s.Admin, $"/api/admin/doctors/{s.Doctor}/closures", new { date = "2030-01-13" });
        var badDate = await Create(s.Admin, $"/api/admin/doctors/{s.Doctor}/closures", new { date = "2030-02-30" });
        var slots = await SlotsAsync(s.Factory, s.Doctor, s.Service, "2030-01-06");
        var partialId = partial.Body.RootElement.GetProperty("id").GetGuid();
        var moved = await Send(s.Admin, HttpMethod.Put, $"/api/admin/doctors/{s.Doctor}/closures/{partialId}", new { date = "2030-01-06", start = "11:30", end = "12:00", expectedVersion = 1 });
        var removed = await Send(s.Admin, HttpMethod.Delete, $"/api/admin/doctors/{s.Doctor}/closures/{partialId}?expectedVersion=2");
        var schedule = await s.Admin.GetAsync($"/api/admin/doctors/{s.Doctor}/schedule");

        Assert.Equal(HttpStatusCode.Created, partial.Status);
        AssertProblem(overlapping, HttpStatusCode.Conflict, "clinic.closure_overlap");
        AssertProblem(coversBooking, HttpStatusCode.Conflict, "clinic.change_affects_bookings");
        Assert.Equal(HttpStatusCode.Created, fullDay.Status);
        Assert.Equal(JsonValueKind.Null, fullDay.Body.RootElement.GetProperty("start").ValueKind);
        AssertProblem(badDate, HttpStatusCode.BadRequest, "clinic.invalid_request");
        Assert.DoesNotContain("2030-01-06T09:00:00Z", slots); // 11:00 closed
        Assert.Contains("2030-01-06T09:30:00Z", slots);
        Assert.Equal(2, moved.Body.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(HttpStatusCode.NoContent, removed.Status);
        Assert.Equal(["2030-01-13"], schedule.Body.RootElement.GetProperty("closures").EnumerateArray().Select(c => c.GetProperty("date").GetString()));
        Assert.Empty(await QueryStringsAsync(await OpenConnectionAsync(), "SELECT kind FROM clinic.doctor_schedule_exceptions WHERE kind <> 'closed'"));
    }

    [Fact]
    public async Task A_schedule_writer_waits_for_an_in_flight_booking_and_then_sees_it()
    {
        var release = new TaskCompletionSource();
        var locked = new TaskCompletionSource();
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IBookingAttemptObserver>(new BlockingBookingObserver(locked, release))));
        var hours = (await QueryStringsAsync(await OpenConnectionAsync(), "SELECT id::text FROM clinic.doctor_working_hours"))[0];

        var booking = BookAsync(s.Factory, s.Doctor, s.Service, SundayTen, 804);
        await locked.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct); // booking holds the SHARED schedule lock
        var writer = Send(s.Admin, HttpMethod.Delete, $"/api/admin/doctors/{s.Doctor}/working-hours/{hours}?expectedVersion=1");
        Assert.True(await WaitForLockWaitersAsync(1) >= 1, "the schedule writer did not wait for the booking");
        release.SetResult();

        Assert.Equal(HttpStatusCode.Created, (await booking).Status);
        AssertProblem(await writer, HttpStatusCode.Conflict, "clinic.change_affects_bookings"); // it saw the new booking
        Assert.Equal(1, await CountAsync("clinic.doctor_working_hours"));
    }

    [Fact]
    public async Task A_booking_waits_for_a_schedule_writer_and_then_revalidates_against_the_new_schedule()
    {
        var release = new TaskCompletionSource();
        var holding = new TaskCompletionSource();
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IClinicAdminObserver>(new BlockingClinicObserver("working_hours.delete", holding, release))));
        var hours = (await QueryStringsAsync(await OpenConnectionAsync(), "SELECT id::text FROM clinic.doctor_working_hours"))[0];

        var writer = Send(s.Admin, HttpMethod.Delete, $"/api/admin/doctors/{s.Doctor}/working-hours/{hours}?expectedVersion=1");
        await holding.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct); // writer holds the EXCLUSIVE schedule lock
        var booking = BookAsync(s.Factory, s.Doctor, s.Service, SundayTen, 805);
        Assert.True(await WaitForLockWaitersAsync(1) >= 1, "the booking did not wait for the schedule writer");
        release.SetResult();

        Assert.Equal(HttpStatusCode.NoContent, (await writer).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await booking).Status); // hours gone: slot_not_bookable
        Assert.Equal(0, await CountAsync("booking.appointments"));
    }

    [Fact]
    public async Task A_service_writer_holds_its_row_so_a_concurrent_new_assignment_waits_and_both_commit_consistently()
    {
        var release = new TaskCompletionSource();
        var holding = new TaskCompletionSource();
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IClinicAdminObserver>(new BlockingClinicObserver("service.update", holding, release))));
        var doctor2 = (await Create(s.Admin, "/api/admin/doctors", new { name = "Dr. Late Joiner" })).Body.RootElement.GetProperty("id").GetGuid();

        var update = Send(s.Admin, HttpMethod.Put, $"/api/admin/services/{s.Service}", new { name = "Checkup v2", durationMinutes = 40, bufferMinutes = 5, expectedVersion = 1 });
        await holding.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct); // service row + all linked doctors locked
        var assign = Send(s.Admin, HttpMethod.Put, $"/api/admin/doctors/{doctor2}/services/{s.Service}");
        Assert.True(await WaitForLockWaitersAsync(1) >= 1, "the assignment did not wait for the service writer");
        release.SetResult();

        var updated = await update;
        Assert.Equal(HttpStatusCode.OK, updated.Status);
        Assert.Equal([s.Doctor], updated.Body.RootElement.GetProperty("service").GetProperty("doctorIds").EnumerateArray().Select(x => x.GetGuid()));
        Assert.Equal(HttpStatusCode.OK, (await assign).Status);
        Assert.Equal(2, await ScalarAsync($"SELECT count(*) FROM clinic.doctor_services WHERE service_id = '{s.Service}'"));
    }

    [Fact]
    public async Task A_failure_before_commit_leaves_no_partial_configuration_or_audit()
    {
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IClinicAdminObserver>(new ThrowingClinicObserver("doctor.rename"))));

        var response = await Send(s.Admin, HttpMethod.Put, $"/api/admin/doctors/{s.Doctor}", new { name = "Never saved", expectedVersion = 1 });

        Assert.Equal(HttpStatusCode.InternalServerError, response.Status);
        Assert.DoesNotContain("forced", response.Body.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM clinic.doctors WHERE name = 'Doctor' AND version = 1"));
        Assert.Equal(0, await CountAsync("clinic.configuration_audit"));
    }

    [Fact]
    public async Task Writes_need_a_session_and_csrf_and_public_routes_have_no_write_methods()
    {
        await using var s = await SeedAsync();
        using var anonymous = Browser(s.Factory);
        await anonymous.RefreshCsrfAsync();

        var unauthenticated = await Create(anonymous, "/api/admin/doctors", new { name = "Intruder" });
        var noCsrf = await s.Admin.SendAsync(HttpMethod.Post, "/api/admin/doctors", new { name = "No token" }, withCsrf: false,
            customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        var noKey = await s.Admin.SendAsync(HttpMethod.Post, "/api/admin/doctors", new { name = "No key" });

        AssertProblem(unauthenticated, HttpStatusCode.Unauthorized, "auth.unauthenticated");
        AssertProblem(noCsrf, HttpStatusCode.Forbidden, "auth.csrf_token_invalid");
        AssertProblem(noKey, HttpStatusCode.BadRequest, "clinic.idempotency_key_required");
        Assert.Equal(1, await CountAsync("clinic.doctors"));
    }

    [Fact]
    public async Task The_configuration_audit_is_append_only()
    {
        await using var s = await SeedAsync();
        await Create(s.Admin, "/api/admin/doctors", new { name = "Dr. Audit" });

        var update = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync("UPDATE clinic.configuration_audit SET change = 'deleted'"));
        var delete = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync("DELETE FROM clinic.configuration_audit"));

        Assert.Equal(Npgsql.PostgresErrorCodes.RestrictViolation, update.SqlState);
        Assert.Equal(Npgsql.PostgresErrorCodes.RestrictViolation, delete.SqlState);
    }

    [Fact]
    public async Task Deadlocks_retry_the_whole_transaction_a_bounded_number_of_times()
    {
        var calls = 0;
        Task<ClinicOutcome> Deadlock(int _)
        {
            calls++;
            throw new Npgsql.PostgresException("deadlock", "ERROR", "ERROR", Npgsql.PostgresErrorCodes.DeadlockDetected);
        }

        var exhausted = await ClinicAdminRunner.RetryAsync(Deadlock, _ => Task.CompletedTask);
        var recovered = await ClinicAdminRunner.RetryAsync(
            n => n < 2 ? throw new Npgsql.PostgresException("deadlock", "ERROR", "ERROR", Npgsql.PostgresErrorCodes.DeadlockDetected) : Task.FromResult<ClinicOutcome>(new ClinicOutcome.Ok(200, null)),
            _ => Task.CompletedTask);

        Assert.Equal(ClinicFailure.TemporarilyUnavailable, Assert.IsType<ClinicOutcome.Failed>(exhausted).Failure);
        Assert.Equal(ClinicAdminRunner.MaxAttempts, calls);
        Assert.IsType<ClinicOutcome.Ok>(recovered);
    }

    [Theory]
    [InlineData("America/New_York", "2030-03-10T13:00:00Z", "2030-03-10T13:30:00Z", true)]  // DST start day: 09:00–09:30 EDT
    [InlineData("America/New_York", "2030-03-10T12:30:00Z", "2030-03-10T13:00:00Z", false)] // 08:30 EDT: before the window
    [InlineData("Africa/Cairo", "2030-01-06T21:30:00Z", "2030-01-06T22:30:00Z", false)]     // crosses local midnight
    public void Impact_checks_use_each_bookings_own_zone_per_date_including_dst(string zone, string start, string end, bool fits)
    {
        var booking = new BookedInterval("DC-AAAAA-AAAAA", Guid.NewGuid(), Guid.NewGuid(), Utc(start), Utc(end), zone, 30, 0);
        var windows = new[] { new ScheduleImpact.Window(DayOfWeek.Sunday, new TimeOnly(9, 0), new TimeOnly(23, 59)) };

        Assert.Equal(fits, ScheduleImpact.Fits(booking, windows, []));
        if (fits)
        {
            Assert.False(ScheduleImpact.Fits(booking, windows, [new ScheduleImpact.Closure(new DateOnly(2030, 3, 10), new TimeOnly(9, 15), new TimeOnly(10, 0))]));
            Assert.False(ScheduleImpact.Fits(booking, windows, [new ScheduleImpact.Closure(new DateOnly(2030, 3, 10), null, null)]));
        }
    }

    private static async Task<List<string>> SlotsAsync(ApiFactory factory, Guid doctor, Guid service, string date)
    {
        using var client = factory.CreateClient();
        var json = JsonDocument.Parse(await client.GetStringAsync($"/api/availability?doctorId={doctor}&serviceId={service}&date={date}", Ct));
        return [.. json.RootElement.GetProperty("slots").EnumerateArray().Select(x => x.GetProperty("startAtUtc").GetString()!)];
    }

    private sealed class BlockingBookingObserver(TaskCompletionSource locked, TaskCompletionSource release) : IBookingAttemptObserver
    {
        public async Task OnLocksAcquiredAsync(int attempt, CancellationToken cancellationToken)
        {
            locked.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class BlockingClinicObserver(string operation, TaskCompletionSource holding, TaskCompletionSource release) : IClinicAdminObserver
    {
        public async Task BeforeCommitAsync(string op, CancellationToken cancellationToken)
        {
            if (op != operation)
            {
                return;
            }

            holding.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class ThrowingClinicObserver(string operation) : IClinicAdminObserver
    {
        public Task BeforeCommitAsync(string op, CancellationToken cancellationToken) =>
            op == operation ? throw new InvalidOperationException("forced failure") : Task.CompletedTask;
    }
}
