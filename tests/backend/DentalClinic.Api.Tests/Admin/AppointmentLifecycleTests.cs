using System.Net;
using System.Text.Json;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Features.AdminAppointments;
using DentalClinic.Modules.Booking.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>
/// MVP-006 staff commands on real PostgreSQL. "Now" is Saturday 2030-01-05 12:00 Cairo (UTC+2); the seeded doctor works
/// Sunday 10:00–13:00 with a 30 + 15 min service; the appointment under test is Sunday 10:00 (08:00Z).
/// </summary>
public sealed class AppointmentLifecycleTests(PostgresDatabaseFixture database) : AdminTestBase(database)
{
    private const string Ten = "2030-01-06T08:00:00Z";
    private const string Eleven = "2030-01-06T09:00:00Z";
    private const string Noon = "2030-01-06T10:00:00Z";

    private sealed record Seeded(ApiFactory Factory, AdminBrowser Admin, string Reference, Guid Doctor, Guid Service) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private async Task<Seeded> SeedAsync(Action<IServiceCollection>? configure = null)
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(duration: 30, buffer: 15, weekday: 0, start: "10:00", end: "13:00");
        var factory = DevFactory(configure: configure);
        var reference = await BookAsync(factory, doctor, service, Ten, 700);
        await ProvisionAsync(factory);
        return new Seeded(factory, await SignedInAsync(factory), reference, doctor, service);
    }

    private async Task<string> BookAsync(ApiFactory factory, Guid doctor, Guid service, string start, int phone)
    {
        using var client = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, client, Phone(phone), "Lifecycle Patient " + phone);
        var response = await PostAsync(client, "/api/appointments", Booking(doctor, service, start, token), NewKey());
        Assert.True(response.Status == HttpStatusCode.Created, $"booking {start}: {(int)response.Status} {response.Body.RootElement}");
        return response.Body.RootElement.GetProperty("reference").GetString()!;
    }

    private async Task<HttpStatusCode> TryBookAsync(ApiFactory factory, Guid doctor, Guid service, string start, int phone)
    {
        using var client = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, client, Phone(phone));
        return (await PostAsync(client, "/api/appointments", Booking(doctor, service, start, token), NewKey())).Status;
    }

    private static Task<AdminResponse> CommandAsync(AdminBrowser admin, string reference, string action, object body, string? key = null) =>
        admin.SendAsync(HttpMethod.Post, $"/api/admin/appointments/{reference}/{action}", body,
            customize: r => r.Headers.Add("Idempotency-Key", key ?? NewKey()));

    private async Task<JsonElement> DetailAsync(AdminBrowser admin, string reference)
    {
        var detail = await admin.GetAsync($"/api/admin/appointments/{reference}");
        Assert.Equal(HttpStatusCode.OK, detail.Status);
        return detail.Body.RootElement;
    }

    private Task<long> RowsAsync(string where) => ScalarAsync("SELECT count(*) FROM " + where);

    private static void AssertProblem(AdminResponse response, HttpStatusCode status, string code)
    {
        Assert.True(response.Status == status, $"expected {(int)status} {code}, got {(int)response.Status} {response.Body.RootElement}");
        Assert.Equal(code, response.Code);
    }

    [Fact]
    public async Task Check_in_start_and_complete_advance_one_version_each_keep_occupancy_and_record_history()
    {
        await using var s = await SeedAsync();

        var checkIn = await CommandAsync(s.Admin, s.Reference, "status", new { status = "checked_in", expectedVersion = 1 });
        var start = await CommandAsync(s.Admin, s.Reference, "status", new { status = "in_progress", expectedVersion = 2 });
        var complete = await CommandAsync(s.Admin, s.Reference, "status", new { status = "completed", expectedVersion = 3, reason = "Treatment done" });

        Assert.All([checkIn, start, complete], r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.Equal(["checked_in", "in_progress", "completed"], new[] { checkIn, start, complete }.Select(r => r.Body.RootElement.GetProperty("status").GetString()));
        Assert.Equal(4, complete.Body.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(1, await RowsAsync("booking.calendar_entries WHERE is_active")); // completed never reopens capacity
        var detail = await DetailAsync(s.Admin, s.Reference);
        Assert.Equal("completed", detail.GetProperty("status").GetString());
        Assert.Empty(detail.GetProperty("allowedActions").EnumerateArray());
        Assert.Equal(["confirmed>checked_in", "checked_in>in_progress", "in_progress>completed"],
            detail.GetProperty("history").EnumerateArray().Select(h => h.GetProperty("fromStatus").GetString() + ">" + h.GetProperty("toStatus").GetString()));
        Assert.Equal(3, await RowsAsync("booking.outbox_messages WHERE type = 'booking.appointment_status_changed.v1' AND status = 'pending'"));
        Assert.Equal(1, await RowsAsync("booking.appointment_history WHERE reason = 'Treatment done'"));
    }

    [Theory]
    [InlineData("in_progress")]
    [InlineData("completed")]
    public async Task Skipping_states_is_an_invalid_transition_and_writes_nothing(string target)
    {
        await using var s = await SeedAsync();

        var response = await CommandAsync(s.Admin, s.Reference, "status", new { status = target, expectedVersion = 1 });

        AssertProblem(response, HttpStatusCode.Conflict, "booking.invalid_state_transition");
        Assert.Equal(0, await RowsAsync("booking.appointment_history"));
        Assert.Equal(1, await RowsAsync("booking.appointments WHERE status = 'confirmed' AND version = 1"));
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("confirmed")]
    [InlineData("no_show")]
    [InlineData(null)]
    public async Task The_status_endpoint_rejects_non_forward_targets_with_400(string? target)
    {
        await using var s = await SeedAsync();

        var response = await CommandAsync(s.Admin, s.Reference, "status", new { status = target, expectedVersion = 1 });

        AssertProblem(response, HttpStatusCode.BadRequest, "admin.invalid_appointment_command");
    }

    [Fact]
    public async Task Terminal_states_allow_no_further_change_and_nothing_rewinds()
    {
        await using var s = await SeedAsync();
        Assert.Equal(HttpStatusCode.OK, (await CommandAsync(s.Admin, s.Reference, "status", new { status = "checked_in", expectedVersion = 1 })).Status);
        Assert.Equal(HttpStatusCode.OK, (await CommandAsync(s.Admin, s.Reference, "cancel", new { expectedVersion = 2, reason = "Patient left" })).Status);

        AssertProblem(await CommandAsync(s.Admin, s.Reference, "status", new { status = "in_progress", expectedVersion = 3 }), HttpStatusCode.Conflict, "booking.invalid_state_transition");
        AssertProblem(await CommandAsync(s.Admin, s.Reference, "cancel", new { expectedVersion = 3, reason = "again" }), HttpStatusCode.Conflict, "booking.invalid_state_transition");
        AssertProblem(await CommandAsync(s.Admin, s.Reference, "reschedule", new { startAtUtc = Eleven, expectedVersion = 3, reason = "x" }), HttpStatusCode.Conflict, "booking.appointment_not_reschedulable");
        Assert.Equal(2, await RowsAsync("booking.appointment_history"));
    }

    [Fact]
    public async Task Cancelling_needs_a_reason_deactivates_the_calendar_entry_and_frees_the_slot()
    {
        await using var s = await SeedAsync();

        var noReason = await CommandAsync(s.Admin, s.Reference, "cancel", new { expectedVersion = 1, reason = "   " });
        var cancelled = await CommandAsync(s.Admin, s.Reference, "cancel", new { expectedVersion = 1, reason = "Patient called to cancel" });

        AssertProblem(noReason, HttpStatusCode.BadRequest, "admin.invalid_appointment_command");
        Assert.True(noReason.Body.RootElement.GetProperty("errors").TryGetProperty("reason", out _));
        Assert.Equal(HttpStatusCode.OK, cancelled.Status);
        Assert.Equal("cancelled", cancelled.Body.RootElement.GetProperty("status").GetString());
        Assert.Equal(0, await RowsAsync("booking.calendar_entries WHERE is_active"));
        Assert.Equal(1, await RowsAsync("booking.appointments WHERE status = 'cancelled'")); // the appointment row is kept
        Assert.Equal(HttpStatusCode.Created, await TryBookAsync(s.Factory, s.Doctor, s.Service, Ten, 701)); // slot free again
        var payload = string.Join("|", await QueryStringsAsync(await OpenConnectionAsync(), "SELECT payload::text FROM booking.outbox_messages WHERE type = 'booking.appointment_cancelled.v1'"));
        Assert.Contains(s.Reference, payload, StringComparison.Ordinal);
        Assert.DoesNotContain("Lifecycle Patient", payload, StringComparison.Ordinal);
        Assert.DoesNotContain(Phone(700), payload, StringComparison.Ordinal);
        Assert.DoesNotContain("Patient called", payload, StringComparison.Ordinal); // reasons stay out of events
    }

    [Fact]
    public async Task A_stale_expected_version_is_412_and_changes_nothing()
    {
        await using var s = await SeedAsync();

        var stale = await CommandAsync(s.Admin, s.Reference, "cancel", new { expectedVersion = 7, reason = "stale screen" });

        AssertProblem(stale, HttpStatusCode.PreconditionFailed, "booking.appointment_version_mismatch");
        Assert.Equal(1, await RowsAsync("booking.calendar_entries WHERE is_active"));
        Assert.Equal(0, await RowsAsync("booking.admin_operations"));
    }

    [Fact]
    public async Task Exact_replays_return_the_stored_result_and_a_changed_payload_with_the_same_key_is_409()
    {
        await using var s = await SeedAsync();
        var key = NewKey();

        var first = await CommandAsync(s.Admin, s.Reference, "status", new { status = "checked_in", expectedVersion = 1 }, key);
        var replay = await CommandAsync(s.Admin, s.Reference, "status", new { status = "checked_in", expectedVersion = 1 }, key);
        var changed = await CommandAsync(s.Admin, s.Reference, "status", new { status = "checked_in", expectedVersion = 1, reason = "different" }, key);

        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Equal(HttpStatusCode.OK, replay.Status);
        Assert.Equal("true", replay.Raw.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(first.Body.RootElement.GetRawText(), replay.Body.RootElement.GetRawText());
        AssertProblem(changed, HttpStatusCode.Conflict, "booking.idempotency_key_conflict");
        Assert.Equal(1, await RowsAsync("booking.appointment_history"));
        Assert.Equal(1, await RowsAsync("booking.outbox_messages WHERE type LIKE 'booking.appointment_status%'"));
    }

    [Fact]
    public async Task Parallel_replays_of_one_key_commit_exactly_once()
    {
        await using var s = await SeedAsync();
        var key = NewKey();

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ =>
            CommandAsync(s.Admin, s.Reference, "cancel", new { expectedVersion = 1, reason = "Duplicate click" }, key)));

        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.Single(results.Select(r => r.Body.RootElement.GetRawText()).Distinct());
        Assert.Equal(1, await RowsAsync("booking.appointment_history"));
        Assert.Equal(1, await RowsAsync("booking.admin_operations"));
        Assert.Equal(1, await RowsAsync("booking.outbox_messages WHERE type = 'booking.appointment_cancelled.v1'"));
    }

    [Fact]
    public async Task Concurrent_different_commands_on_the_same_version_have_exactly_one_winner()
    {
        await using var s = await SeedAsync();

        var results = await Task.WhenAll(
            CommandAsync(s.Admin, s.Reference, "cancel", new { expectedVersion = 1, reason = "Cancel race" }),
            CommandAsync(s.Admin, s.Reference, "status", new { status = "checked_in", expectedVersion = 1 }),
            CommandAsync(s.Admin, s.Reference, "reschedule", new { startAtUtc = Eleven, expectedVersion = 1, reason = "Move race" }));

        Assert.Equal(1, results.Count(r => r.Status == HttpStatusCode.OK));
        Assert.All(results.Where(r => r.Status != HttpStatusCode.OK), r => AssertProblem(r, HttpStatusCode.PreconditionFailed, "booking.appointment_version_mismatch"));
        Assert.Equal(1, await RowsAsync("booking.appointment_history"));
        Assert.Equal(1, await RowsAsync("booking.appointments WHERE version = 2"));
    }

    [Fact]
    public async Task Rescheduling_moves_the_appointment_and_its_calendar_entry_together_and_frees_the_old_slot()
    {
        await using var s = await SeedAsync();

        var moved = await CommandAsync(s.Admin, s.Reference, "reschedule", new { startAtUtc = Eleven, expectedVersion = 1, reason = "Doctor asked" });

        Assert.Equal(HttpStatusCode.OK, moved.Status);
        Assert.Equal("2030-01-06T11:00:00+02:00", moved.Body.RootElement.GetProperty("startLocal").GetString());
        Assert.Equal(1, await RowsAsync($"booking.appointments a JOIN booking.calendar_entries c ON c.id = a.calendar_entry_id WHERE a.start_at_utc = '{Eleven}' AND c.start_at_utc = '{Eleven}' AND c.end_at_utc = '2030-01-06T09:45:00Z' AND a.end_at_utc = c.end_at_utc AND c.is_active AND a.status = 'confirmed' AND a.version = 2 AND a.duration_minutes = 30"));
        Assert.Equal(1, await RowsAsync("booking.calendar_entries")); // the same entry moved; nothing duplicated
        Assert.Equal(1, await RowsAsync($"booking.appointment_history WHERE action = 'rescheduled' AND from_start_at_utc = '{Ten}' AND to_start_at_utc = '{Eleven}'"));
        Assert.Equal(1, await RowsAsync("booking.outbox_messages WHERE type = 'booking.appointment_rescheduled.v1'"));
        Assert.Equal(HttpStatusCode.Created, await TryBookAsync(s.Factory, s.Doctor, s.Service, Ten, 702));
    }

    [Fact]
    public async Task Rescheduling_onto_an_occupied_time_is_409_and_keeps_the_original_slot()
    {
        await using var s = await SeedAsync();
        await BookAsync(s.Factory, s.Doctor, s.Service, Eleven, 703);

        var response = await CommandAsync(s.Admin, s.Reference, "reschedule", new { startAtUtc = Eleven, expectedVersion = 1, reason = "Try" });

        AssertProblem(response, HttpStatusCode.Conflict, "booking.slot_unavailable");
        Assert.Equal(1, await RowsAsync($"booking.appointments a JOIN booking.calendar_entries c ON c.id = a.calendar_entry_id WHERE a.reference = '{s.Reference}' AND a.start_at_utc = '{Ten}' AND c.start_at_utc = '{Ten}' AND c.is_active AND a.version = 1"));
        Assert.Equal(0, await RowsAsync("booking.appointment_history"));
        Assert.Equal(0, await RowsAsync("booking.outbox_messages WHERE type LIKE 'booking.appointment_res%'"));
    }

    [Fact]
    public async Task A_booking_that_takes_the_target_while_a_reschedule_is_in_flight_wins_and_the_reschedule_rolls_back()
    {
        Seeded? seeded = null;
        var raced = false;
        await using var s = seeded = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<ILifecycleAttemptObserver>(
            new CallbackObserver(async _ =>
            {
                if (raced)
                {
                    return;
                }

                raced = true;
                Assert.Equal(HttpStatusCode.Created, await TryBookAsync(seeded!.Factory, seeded.Doctor, seeded.Service, Eleven, 704));
            }))));

        var response = await CommandAsync(s.Admin, s.Reference, "reschedule", new { startAtUtc = Eleven, expectedVersion = 1, reason = "Race" });

        AssertProblem(response, HttpStatusCode.Conflict, "booking.slot_unavailable"); // exclusion constraint decided
        Assert.Equal(1, await RowsAsync($"booking.appointments WHERE reference = '{s.Reference}' AND start_at_utc = '{Ten}' AND version = 1"));
        Assert.Equal(2, await RowsAsync("booking.calendar_entries WHERE is_active"));
        Assert.Equal(0, await RowsAsync("booking.appointment_history"));
    }

    [Fact]
    public async Task A_failure_in_the_middle_of_a_cancellation_rolls_everything_back_and_frees_nothing()
    {
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<ILifecycleAttemptObserver>(
            new CallbackObserver(_ => throw new InvalidOperationException("forced failure")))));

        var response = await CommandAsync(s.Admin, s.Reference, "cancel", new { expectedVersion = 1, reason = "Will fail" });

        Assert.Equal(HttpStatusCode.InternalServerError, response.Status);
        Assert.DoesNotContain("forced failure", response.Body.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(1, await RowsAsync("booking.appointments WHERE status = 'confirmed' AND version = 1"));
        Assert.Equal(1, await RowsAsync("booking.calendar_entries WHERE is_active"));
        Assert.Equal(0, await RowsAsync("booking.appointment_history") + await RowsAsync("booking.admin_operations"));
        Assert.Equal(0, await RowsAsync("booking.outbox_messages WHERE type <> 'booking.appointment_confirmed.v1'"));
        Assert.Equal(HttpStatusCode.Conflict, await TryBookAsync(s.Factory, s.Doctor, s.Service, Ten, 705)); // slot still taken
    }

    [Theory]
    [InlineData("2030-01-06T08:10:00Z", HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable")] // off the 30-min grid
    [InlineData("2030-01-06T11:00:00Z", HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable")] // 13:00 local: outside hours
    [InlineData("2030-01-04T08:00:00Z", HttpStatusCode.UnprocessableEntity, "booking.date_in_past")]
    [InlineData("2030-03-03T08:00:00Z", HttpStatusCode.UnprocessableEntity, "booking.date_beyond_booking_window")]
    [InlineData(Ten, HttpStatusCode.Conflict, "booking.reschedule_unchanged")]
    public async Task Ineligible_reschedule_targets_are_refused_with_stable_codes(string start, HttpStatusCode status, string code)
    {
        await using var s = await SeedAsync();

        var response = await CommandAsync(s.Admin, s.Reference, "reschedule", new { startAtUtc = start, expectedVersion = 1, reason = "Try" });

        AssertProblem(response, status, code);
        Assert.Equal(1, await RowsAsync($"booking.appointments WHERE start_at_utc = '{Ten}' AND version = 1"));
    }

    [Fact]
    public async Task A_service_whose_duration_changed_since_booking_cannot_be_moved()
    {
        await using var s = await SeedAsync();
        await ExecuteAsync("UPDATE clinic.services SET duration_minutes = 45");

        var options = await s.Admin.GetAsync($"/api/admin/appointments/{s.Reference}/reschedule-options?date=2030-01-06");
        var response = await CommandAsync(s.Admin, s.Reference, "reschedule", new { startAtUtc = Noon, expectedVersion = 1, reason = "Try" });

        AssertProblem(new AdminResponse(options.Status, options.Body, options.Raw), HttpStatusCode.Conflict, "booking.service_duration_changed");
        AssertProblem(response, HttpStatusCode.Conflict, "booking.service_duration_changed");
    }

    [Fact]
    public async Task Checked_in_appointments_cannot_be_rescheduled()
    {
        await using var s = await SeedAsync();
        await CommandAsync(s.Admin, s.Reference, "status", new { status = "checked_in", expectedVersion = 1 });

        AssertProblem(await CommandAsync(s.Admin, s.Reference, "reschedule", new { startAtUtc = Eleven, expectedVersion = 2, reason = "x" }),
            HttpStatusCode.Conflict, "booking.appointment_not_reschedulable");
    }

    [Fact]
    public async Task Reschedule_options_list_real_free_starts_and_ignore_the_appointments_own_interval()
    {
        await using var s = await SeedAsync();
        await BookAsync(s.Factory, s.Doctor, s.Service, Noon, 706);

        var response = await s.Admin.GetAsync($"/api/admin/appointments/{s.Reference}/reschedule-options?date=2030-01-06");

        Assert.Equal(HttpStatusCode.OK, response.Status);
        var starts = response.Body.RootElement.GetProperty("slots").EnumerateArray().Select(x => x.GetProperty("startAtUtc").GetString()).ToList();
        Assert.Equal(["2030-01-06T08:30:00Z", "2030-01-06T09:00:00Z"], starts); // 10:00 is its own; 11:30+ overlaps 12:00 / closes 13:00
        Assert.Equal(1, response.Body.RootElement.GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task Commands_need_a_session_csrf_an_idempotency_key_and_record_the_server_side_staff_id()
    {
        await using var s = await SeedAsync();
        using var anonymous = Browser(s.Factory);
        await anonymous.RefreshCsrfAsync();

        var unauthenticated = await CommandAsync(anonymous, s.Reference, "cancel", new { expectedVersion = 1, reason = "x" });
        var noCsrf = await s.Admin.SendAsync(HttpMethod.Post, $"/api/admin/appointments/{s.Reference}/cancel", new { expectedVersion = 1, reason = "x" },
            withCsrf: false, customize: r => r.Headers.Add("Idempotency-Key", NewKey()));
        var noKey = await s.Admin.SendAsync(HttpMethod.Post, $"/api/admin/appointments/{s.Reference}/cancel", new { expectedVersion = 1, reason = "x" });
        var spoofed = await CommandAsync(s.Admin, s.Reference, "status",
            new { status = "checked_in", expectedVersion = 1, staffAccountId = Guid.NewGuid() }); // ignored field

        AssertProblem(unauthenticated, HttpStatusCode.Unauthorized, "auth.unauthenticated");
        AssertProblem(noCsrf, HttpStatusCode.Forbidden, "auth.csrf_token_invalid");
        AssertProblem(noKey, HttpStatusCode.BadRequest, "booking.idempotency_key_required");
        Assert.Equal(HttpStatusCode.OK, spoofed.Status);
        Assert.Equal(1, await RowsAsync("booking.appointment_history h JOIN identity_access.staff_accounts a ON a.id = h.staff_account_id WHERE a.username = 'owner.test'"));
        Assert.Equal(1, await RowsAsync("booking.appointment_history"));
    }

    [Fact]
    public async Task A_disabled_staff_account_can_no_longer_change_appointments()
    {
        await using var s = await SeedAsync();
        await RunCliAsync(s.Factory, new QueuedSecrets(), "disable", "--username", AdminUser);

        var response = await CommandAsync(s.Admin, s.Reference, "cancel", new { expectedVersion = 1, reason = "x" });

        // The session is rejected first; the CSRF token was bound to that identity, so either layer may answer.
        Assert.True(response.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, $"{(int)response.Status}");
        Assert.Equal(0, await RowsAsync("booking.appointment_history"));
        Assert.Equal(1, await RowsAsync("booking.calendar_entries WHERE is_active"));
    }

    [Fact]
    public async Task Patient_routes_expose_no_staff_actions()
    {
        await using var s = await SeedAsync();
        using var client = s.Factory.CreateClient();

        using var cancel = await client.PostAsync($"/api/appointments/{s.Reference}/cancel", null, Ct);

        Assert.True(cancel.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task Staff_change_events_stay_pending_untouched_while_confirmations_are_dispatched()
    {
        await using var s = await SeedAsync();
        await CommandAsync(s.Admin, s.Reference, "status", new { status = "checked_in", expectedVersion = 1 });

        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchBatchAsync("lifecycle-worker", Ct);
        }

        Assert.Equal(1, await RowsAsync("booking.outbox_messages WHERE type = 'booking.appointment_confirmed.v1' AND status = 'sent'"));
        Assert.Equal(1, await RowsAsync("booking.outbox_messages WHERE type = 'booking.appointment_status_changed.v1' AND status = 'pending' AND attempts = 0 AND locked_by IS NULL"));
    }

    [Fact]
    public async Task History_is_append_only_in_the_database()
    {
        await using var s = await SeedAsync();
        await CommandAsync(s.Admin, s.Reference, "status", new { status = "checked_in", expectedVersion = 1 });

        var update = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync("UPDATE booking.appointment_history SET reason = 'rewritten'"));
        var delete = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync("DELETE FROM booking.appointment_history"));

        Assert.Equal(Npgsql.PostgresErrorCodes.RestrictViolation, update.SqlState);
        Assert.Equal(Npgsql.PostgresErrorCodes.RestrictViolation, delete.SqlState);
        Assert.Equal(1, await RowsAsync("booking.appointment_history"));
    }

    [Fact]
    public async Task Detail_lists_allowed_actions_from_the_current_state()
    {
        await using var s = await SeedAsync();

        var confirmed = await DetailAsync(s.Admin, s.Reference);
        await CommandAsync(s.Admin, s.Reference, "status", new { status = "checked_in", expectedVersion = 1 });
        var checkedIn = await DetailAsync(s.Admin, s.Reference);

        Assert.Equal(["checked_in", "cancel", "reschedule"], confirmed.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal(["in_progress", "cancel"], checkedIn.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal(2, checkedIn.GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task After_a_clinic_time_zone_change_receipts_events_views_and_storage_agree_on_each_appointments_zone()
    {
        // Booked under zone A (Cairo, UTC+2 in January): one appointment will be moved, the other only checked in.
        await using var cairo = await SeedAsync();
        var untouched = await BookAsync(cairo.Factory, cairo.Doctor, cairo.Service, Noon, 710);

        // The clinic zone setting changes to B (Riyadh, UTC+3); same database, same doctor hours (now Riyadh-local).
        await using var riyadh = DevFactory(settings: DevSettings(("TestPolicy:TimeZoneId", "Asia/Riyadh")));
        using var admin = await SignedInAsync(riyadh);
        const string RiyadhNoon = "2030-01-06T09:00:00Z"; // 12:00 Riyadh

        var moved = await CommandAsync(admin, cairo.Reference, "reschedule", new { startAtUtc = RiyadhNoon, expectedVersion = 1, reason = "Zone test" });
        var movedThenCheckedIn = await CommandAsync(admin, cairo.Reference, "status", new { status = "checked_in", expectedVersion = 2 });
        var stayedCheckedIn = await CommandAsync(admin, untouched, "status", new { status = "checked_in", expectedVersion = 1 });

        // Moved appointment: validated in Riyadh, so EVERYTHING describes it in Riyadh.
        Assert.Equal(HttpStatusCode.OK, moved.Status);
        Assert.Equal("2030-01-06T12:00:00+03:00", moved.Body.RootElement.GetProperty("startLocal").GetString());
        Assert.Equal("2030-01-06T12:00:00+03:00", movedThenCheckedIn.Body.RootElement.GetProperty("startLocal").GetString());
        var detail = await DetailAsync(admin, cairo.Reference);
        Assert.Equal("Asia/Riyadh", detail.GetProperty("timeZone").GetString());
        Assert.Equal("2030-01-06T12:00:00+03:00", detail.GetProperty("startLocal").GetString());
        var move = detail.GetProperty("history")[0];
        Assert.Equal("Africa/Cairo", move.GetProperty("fromTimeZone").GetString()); // original zone kept as history
        Assert.Equal("2030-01-06T10:00:00+02:00", move.GetProperty("fromStartLocal").GetString());
        Assert.Equal("Asia/Riyadh", move.GetProperty("toTimeZone").GetString());
        Assert.Equal("2030-01-06T12:00:00+03:00", move.GetProperty("toStartLocal").GetString());
        Assert.Equal(1, await RowsAsync($"booking.appointments WHERE reference = '{cairo.Reference}' AND time_zone_id = 'Asia/Riyadh'"));
        Assert.Equal(2, await RowsAsync("booking.outbox_messages WHERE type IN ('booking.appointment_rescheduled.v1', 'booking.appointment_status_changed.v1') AND payload->>'timeZoneId' = 'Asia/Riyadh'"));

        // Never-moved appointment: still described in its booking zone by the receipt, the list and the event.
        Assert.Equal("2030-01-06T12:00:00+02:00", stayedCheckedIn.Body.RootElement.GetProperty("startLocal").GetString());
        var listed = (await admin.GetAsync($"/api/admin/appointments?reference={untouched}&from=2030-01-06&to=2030-01-06")).Body.RootElement.GetProperty("items")[0];
        Assert.Equal("Africa/Cairo", listed.GetProperty("timeZone").GetString());
        Assert.Equal("2030-01-06T12:00:00+02:00", listed.GetProperty("startLocal").GetString());
        Assert.Equal(1, await RowsAsync($"booking.appointments WHERE reference = '{untouched}' AND time_zone_id = 'Africa/Cairo'"));
        Assert.Equal(1, await RowsAsync("booking.outbox_messages WHERE type = 'booking.appointment_status_changed.v1' AND payload->>'timeZoneId' = 'Africa/Cairo'"));
    }

    [Fact]
    public async Task Across_midnight_every_listed_appointment_has_a_calendar_date_inside_the_filtered_range_in_both_zone_directions()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(duration: 30, buffer: 0, weekday: 0, start: "22:00", end: "23:59");
        await InsertWorkingHoursAsync(doctor, 1, "00:00", "01:00"); // Monday just after midnight
        const string CairoLate = "2030-01-06T21:00:00Z";    // Sun 23:00 Cairo  = Mon 00:00 Riyadh
        const string RiyadhEarly = "2030-01-06T21:30:00Z";  // Mon 00:30 Riyadh = Sun 23:30 Cairo
        await using var cairoHost = DevFactory();
        await using var riyadhHost = DevFactory(settings: DevSettings(("TestPolicy:TimeZoneId", "Asia/Riyadh")));
        var bookedInCairo = await BookAsync(cairoHost, doctor, service, CairoLate, 720);
        var bookedInRiyadh = await BookAsync(riyadhHost, doctor, service, RiyadhEarly, 721);
        await ProvisionAsync(cairoHost);

        async Task<List<JsonElement>> ListAsync(ApiFactory host, string date)
        {
            using var admin = await SignedInAsync(host);
            var page = await admin.GetAsync($"/api/admin/appointments?from={date}&to={date}");
            Assert.Equal(HttpStatusCode.OK, page.Status);
            var items = page.Body.RootElement.GetProperty("items").EnumerateArray().ToList();
            Assert.All(items, i => Assert.Equal(date, i.GetProperty("calendarDate").GetString())); // never outside the filter
            return items;
        }

        // Calendar in Riyadh: both are Monday Jan 7; Sunday is empty.
        var riyadhMonday = await ListAsync(riyadhHost, "2030-01-07");
        Assert.Empty(await ListAsync(riyadhHost, "2030-01-06"));
        var a = riyadhMonday.Single(i => i.GetProperty("reference").GetString() == bookedInCairo);
        Assert.Equal("2030-01-07T00:00:00+03:00", a.GetProperty("calendarStartLocal").GetString());
        Assert.Equal("2030-01-07T00:30:00+03:00", a.GetProperty("calendarEndLocal").GetString());
        Assert.Equal("2030-01-06T23:00:00+02:00", a.GetProperty("startLocal").GetString()); // stored-zone snapshot kept
        Assert.Equal("Africa/Cairo", a.GetProperty("timeZone").GetString());
        Assert.Equal(2, riyadhMonday.Count);

        // Calendar in Cairo: both are Sunday Jan 6; Monday is empty. One database = one policy (MVP-012): switch it back.
        SetPolicy("Africa/Cairo");
        var cairoSunday = await ListAsync(cairoHost, "2030-01-06");
        Assert.Empty(await ListAsync(cairoHost, "2030-01-07"));
        var b = cairoSunday.Single(i => i.GetProperty("reference").GetString() == bookedInRiyadh);
        Assert.Equal("2030-01-06T23:30:00+02:00", b.GetProperty("calendarStartLocal").GetString());
        Assert.Equal("2030-01-07T00:30:00+03:00", b.GetProperty("startLocal").GetString());
        Assert.Equal("Asia/Riyadh", b.GetProperty("timeZone").GetString());
        Assert.Equal(2, cairoSunday.Count);

        // The detail uses the same calendar projection as the list.
        using var cairoAdmin = await SignedInAsync(cairoHost);
        Assert.Equal("2030-01-06", (await DetailAsync(cairoAdmin, bookedInRiyadh)).GetProperty("calendarDate").GetString());
    }

    private sealed class CallbackObserver(Func<LifecycleCommand, Task> callback) : ILifecycleAttemptObserver
    {
        public Task BeforeWriteAsync(LifecycleCommand command, int attempt, CancellationToken cancellationToken) => callback(command);
    }
}
