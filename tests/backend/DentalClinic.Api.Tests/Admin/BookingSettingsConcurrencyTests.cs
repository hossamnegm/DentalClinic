using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Features.AdminAppointments;
using DentalClinic.Modules.Booking.Features.AdminBookingSettings;
using DentalClinic.Modules.Booking.Features.CreateAppointment;
using DentalClinic.Modules.Booking.Features.StaffBooking;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>
/// MVP-012 policy lock protocol (DEC-024) with real concurrent PostgreSQL transactions through the real HTTP API.
/// Each test pauses one side INSIDE its transaction (test observers) and proves the other side really waits on the
/// <c>booking:policy</c> advisory lock (pg_stat_activity), then checks which policy the command was validated against.
/// Grid change used throughout: 15 → 30 minutes, so Sunday 10:15 Cairo (08:15Z) is bookable only under the old policy.
/// </summary>
public sealed class BookingSettingsConcurrencyTests(PostgresDatabaseFixture database) : AdminTestBase(database)
{
    private const string OffGridUnderNewPolicy = "2030-01-06T08:15:00Z"; // 10:15 Cairo
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private sealed record Seeded(ApiFactory Factory, AdminBrowser Admin, Guid Doctor, Guid Service) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private async Task<Seeded> SeedAsync(Action<IServiceCollection> configure)
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync(duration: 30, buffer: 0, weekday: 0, start: "10:00", end: "12:00");
        var factory = DevFactory(settings: BookingSettingsTests.Settings((15, 0, 14)), configure: configure);
        await ProvisionAsync(factory);
        return new Seeded(factory, await SignedInAsync(factory), doctor, service);
    }

    /// <summary>A request in the signed-in staff session on its own client: safe to run concurrently with others.</summary>
    private static async Task<AdminResponse> SendAsync(Seeded s, HttpMethod method, string path, object body, string? key = null)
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
        var text = await response.Content.ReadAsStringAsync(Ct);
        return new AdminResponse(response.StatusCode, JsonDocument.Parse(text.Length == 0 ? "{}" : text), response);
    }

    private static Task<AdminResponse> SaveAsync(Seeded s, int slot, int version) =>
        SendAsync(s, HttpMethod.Put, BookingSettingsTests.Url, new { slotIncrementMinutes = slot, minimumLeadTimeMinutes = 0, maximumDaysAhead = 14, expectedVersion = version });

    private static Task<AdminResponse> StaffBookAsync(Seeded s, string start, int phone) =>
        SendAsync(s, HttpMethod.Post, "/api/admin/appointments",
            new { patientName = "Race Patient " + phone, phone = Phone(phone), doctorId = s.Doctor, serviceId = s.Service, startAtUtc = start }, NewKey());

    private static Task<AdminResponse> RescheduleAsync(Seeded s, string reference, string start, int version) =>
        SendAsync(s, HttpMethod.Post, $"/api/admin/appointments/{reference}/reschedule", new { startAtUtc = start, expectedVersion = version, reason = "Race" }, NewKey());

    private async Task<(HttpStatusCode Status, string? Code)> PatientBookAsync(Seeded s, string token, string start)
    {
        using var client = s.Factory.CreateClient();
        var response = await PostAsync(client, "/api/appointments", Booking(s.Doctor, s.Service, start, token), NewKey());
        return (response.Status, response.Body.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null);
    }

    /// <summary>Waits until a backend of this test database is blocked on an ADVISORY lock (the policy lock).</summary>
    private async Task WaitForPolicyLockWaiterAsync()
    {
        for (var i = 0; i < 400; i++)
        {
            if (await ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND wait_event = 'advisory'") > 0)
            {
                return;
            }

            await Task.Delay(25, Ct);
        }

        throw new TimeoutException("Nothing started waiting on the policy advisory lock.");
    }

    private Task<long> PolicyVersionAsync() => ScalarAsync("SELECT version FROM booking.booking_policy");

    private static void AssertStatus(AdminResponse response, HttpStatusCode status, string? code = null) =>
        Assert.True(response.Status == status && (code is null || response.Code == code), $"expected {(int)status} {code}, got {(int)response.Status} {response.Body.RootElement}");

    // ------------------------------------------------------------------ booking in flight → settings save waits

    [Fact]
    public async Task A_save_waits_for_an_in_flight_patient_booking_which_then_commits_under_the_policy_it_validated()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cleanup = new Releaser(release);
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IBookingAttemptObserver>(new BookingGate(held, release))));
        using var patient = s.Factory.CreateClient();
        var token = await VerifyPhoneAsync(s.Factory, patient, Phone(1));

        var booking = PatientBookAsync(s, token, OffGridUnderNewPolicy);
        await held.Task.WaitAsync(Wait, Ct);       // the booking holds the shared policy lock (+ key and schedule locks)
        var save = SaveAsync(s, 30, 1);
        await WaitForPolicyLockWaiterAsync();       // the save cannot take the exclusive lock while the booking runs
        Assert.Equal(1, await PolicyVersionAsync());
        release.TrySetResult();

        Assert.Equal((HttpStatusCode.Created, null), await booking); // validated and committed under version 1 (grid 15)
        AssertStatus(await save, HttpStatusCode.OK);
        Assert.Equal(2, await PolicyVersionAsync());
        Assert.Equal(1, await CountAsync("booking.appointments"));
        // From now on the new grid applies.
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable"),
            await PatientBookAsync(s, await VerifyPhoneAsync(s.Factory, patient, Phone(2)), "2030-01-06T09:15:00Z"));
    }

    [Fact]
    public async Task A_save_waits_for_an_in_flight_reschedule_holding_its_row_locks_and_neither_deadlocks()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = false;
        using var cleanup = new Releaser(release);
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<ILifecycleAttemptObserver>(
            new LifecycleGate(async () =>
            {
                if (!Volatile.Read(ref armed))
                {
                    return;
                }

                held.TrySetResult();
                await release.Task;
            }))));
        var booked = await StaffBookAsync(s, "2030-01-06T08:00:00Z", 1);
        AssertStatus(booked, HttpStatusCode.Created);
        var reference = booked.Body.RootElement.GetProperty("reference").GetString()!;
        Volatile.Write(ref armed, true);

        var reschedule = RescheduleAsync(s, reference, OffGridUnderNewPolicy, 1);
        await held.Task.WaitAsync(Wait, Ct);       // policy (shared) + key + schedule + appointment/entry row locks held, validated
        var save = SaveAsync(s, 30, 1);
        await WaitForPolicyLockWaiterAsync();
        release.TrySetResult();

        AssertStatus(await reschedule, HttpStatusCode.OK); // committed under the policy it validated (grid 15)
        AssertStatus(await save, HttpStatusCode.OK);
        Assert.Equal([$"2|{OffGridUnderNewPolicy}"], await QueryAsync("SELECT version || '|' || to_char(start_at_utc AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS\"Z\"') FROM booking.appointments"));
        Assert.Equal(2, await PolicyVersionAsync());
    }

    // ------------------------------------------------------------------ settings save in flight → commands wait, then see it

    [Fact]
    public async Task A_patient_booking_started_during_an_uncommitted_save_waits_and_is_validated_against_the_new_policy()
    {
        var (held, release, gate) = SaveGate();
        using var cleanup = new Releaser(release);
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IBookingSettingsObserver>(gate)));
        using var patient = s.Factory.CreateClient();
        var token = await VerifyPhoneAsync(s.Factory, patient, Phone(1));

        var save = SaveAsync(s, 30, 1);
        await held.Task.WaitAsync(Wait, Ct);       // new values written, exclusive lock held, not committed
        var booking = PatientBookAsync(s, token, OffGridUnderNewPolicy);
        await WaitForPolicyLockWaiterAsync();       // the booking transaction waits before reading any policy
        release.TrySetResult();

        AssertStatus(await save, HttpStatusCode.OK);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable"), await booking); // fresh read: grid 30
        Assert.Equal(0, await CountAsync("booking.appointments"));
    }

    [Fact]
    public async Task A_staff_booking_started_during_an_uncommitted_save_waits_and_is_validated_against_the_new_policy()
    {
        var (held, release, gate) = SaveGate();
        using var cleanup = new Releaser(release);
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IBookingSettingsObserver>(gate)));

        var save = SaveAsync(s, 30, 1);
        await held.Task.WaitAsync(Wait, Ct);
        var booking = StaffBookAsync(s, OffGridUnderNewPolicy, 1);
        await WaitForPolicyLockWaiterAsync();
        release.TrySetResult();

        AssertStatus(await save, HttpStatusCode.OK);
        AssertStatus(await booking, HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");
        Assert.Equal(0, await CountAsync("booking.appointments"));
        Assert.Equal(0, await CountAsync("patients.patients")); // nothing of the attempt survived
    }

    [Fact]
    public async Task A_reschedule_started_during_an_uncommitted_save_waits_and_is_validated_against_the_new_policy()
    {
        var (held, release, gate) = SaveGate(armedFromStart: false);
        using var cleanup = new Releaser(release);
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IBookingSettingsObserver>(gate)));
        var booked = await StaffBookAsync(s, "2030-01-06T08:00:00Z", 1);
        AssertStatus(booked, HttpStatusCode.Created);
        var reference = booked.Body.RootElement.GetProperty("reference").GetString()!;
        gate.Arm();

        var save = SaveAsync(s, 30, 1);
        await held.Task.WaitAsync(Wait, Ct);
        var reschedule = RescheduleAsync(s, reference, OffGridUnderNewPolicy, 1);
        await WaitForPolicyLockWaiterAsync();       // waits BEFORE the key, schedule and row locks (policy lock first)
        release.TrySetResult();

        AssertStatus(await save, HttpStatusCode.OK);
        AssertStatus(await reschedule, HttpStatusCode.UnprocessableEntity, "booking.slot_not_bookable");
        Assert.Equal(["1|2030-01-06T08:00:00Z"], await QueryAsync("SELECT version || '|' || to_char(start_at_utc AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS\"Z\"') FROM booking.appointments"));
        Assert.Equal(0, await CountAsync("booking.appointment_history"));
    }

    [Fact]
    public async Task Two_admins_saving_the_same_version_at_once_commit_exactly_one_change_and_the_other_gets_412()
    {
        var (held, release, gate) = SaveGate(once: true);
        using var cleanup = new Releaser(release);
        await using var s = await SeedAsync(services => services.Replace(ServiceDescriptor.Singleton<IBookingSettingsObserver>(gate)));
        await ProvisionAsync(s.Factory, "second.admin");
        using var secondBrowser = await SignedInAsync(s.Factory, "second.admin");
        var second = s with { Admin = secondBrowser };

        var first = SaveAsync(s, 30, 1);
        await held.Task.WaitAsync(Wait, Ct);
        var competing = SendAsync(second, HttpMethod.Put, BookingSettingsTests.Url,
            new { slotIncrementMinutes = 20, minimumLeadTimeMinutes = 0, maximumDaysAhead = 14, expectedVersion = 1 });
        await WaitForPolicyLockWaiterAsync();
        release.TrySetResult();

        AssertStatus(await first, HttpStatusCode.OK);
        AssertStatus(await competing, HttpStatusCode.PreconditionFailed, BookingSettingsEndpoints.VersionMismatchCode);
        Assert.Equal(["30|2"], await QueryAsync("SELECT slot_increment_minutes || '|' || version FROM booking.booking_policy"));
        Assert.Equal(1, await CountAsync("booking.booking_policy_history"));
    }

    [Fact]
    public async Task Concurrent_bookings_reschedules_and_saves_never_deadlock_or_fail_unexpectedly_and_keep_version_and_audit_aligned()
    {
        await using var s = await SeedAsync(_ => { });
        await InsertWorkingHoursAsync(s.Doctor, 1, "10:00", "14:00"); // Monday too
        var references = new List<string>();
        foreach (var (start, phone) in new[] { ("2030-01-07T08:00:00Z", 900), ("2030-01-07T09:00:00Z", 901), ("2030-01-07T10:00:00Z", 902) })
        {
            var booked = await StaffBookAsync(s, start, phone);
            AssertStatus(booked, HttpStatusCode.Created);
            references.Add(booked.Body.RootElement.GetProperty("reference").GetString()!);
        }

        var starts = Enumerable.Range(0, 8).Select(i => new DateTime(2030, 1, 6, 8, 0, 0, DateTimeKind.Utc).AddMinutes(15 * i).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture)).ToList();
        var work = new List<Task<AdminResponse>>();
        work.AddRange(starts.Select((start, i) => StaffBookAsync(s, start, 100 + i)));
        work.AddRange(references.Select((reference, i) => RescheduleAsync(s, reference, $"2030-01-07T{11 + i % 2}:{(i == 2 ? "30" : "00")}:00Z", 1)));
        work.AddRange(Enumerable.Range(0, 6).Select(i => SaveAsync(s, i % 2 == 0 ? 30 : 15, 1 + i / 2)));

        var results = await Task.WhenAll(work);

        var allowed = new HashSet<HttpStatusCode> { HttpStatusCode.OK, HttpStatusCode.Created, HttpStatusCode.Conflict, HttpStatusCode.PreconditionFailed, HttpStatusCode.UnprocessableEntity };
        Assert.All(results, r => Assert.True(allowed.Contains(r.Status), $"{(int)r.Status} {r.Body.RootElement}"));
        Assert.DoesNotContain(results, r => r.Code is "booking.temporarily_unavailable" or BookingSettingsEndpoints.UnavailableCode);
        var version = await PolicyVersionAsync();
        Assert.Equal(version - 1, await CountAsync("booking.booking_policy_history"));
        Assert.Equal(results.Count(r => r.Status == HttpStatusCode.OK && r.Body.RootElement.TryGetProperty("changed", out var c) && c.GetBoolean()), version - 1);
        Assert.Equal(0, await ScalarAsync(
            "SELECT count(*) FROM booking.calendar_entries a JOIN booking.calendar_entries b ON a.id < b.id AND a.doctor_id = b.doctor_id AND a.is_active AND b.is_active " +
            "AND a.start_at_utc < b.end_at_utc AND b.start_at_utc < a.end_at_utc"));
    }

    private async Task<List<string>> QueryAsync(string sql)
    {
        await using var connection = await OpenConnectionAsync();
        return await QueryStringsAsync(connection, sql);
    }

    private static (TaskCompletionSource Held, TaskCompletionSource Release, SettingsGate Gate) SaveGate(bool once = false, bool armedFromStart = true)
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new SettingsGate(held, release, once);
        if (armedFromStart)
        {
            gate.Arm();
        }

        return (held, release, gate);
    }

    /// <summary>Pauses a settings save after its writes, before COMMIT (exclusive policy lock and row lock held).</summary>
    private sealed class SettingsGate(TaskCompletionSource held, TaskCompletionSource release, bool once) : IBookingSettingsObserver
    {
        private int armed;
        private int calls;

        public void Arm() => Volatile.Write(ref armed, 1);

        public Task AfterLockAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task BeforeCommitAsync(CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref armed) == 0 || (once && Interlocked.Increment(ref calls) > 1))
            {
                return;
            }

            held.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>Pauses the first patient booking attempt right after its locks (policy shared, key, schedule).</summary>
    private sealed class BookingGate(TaskCompletionSource held, TaskCompletionSource release) : IBookingAttemptObserver
    {
        private int calls;

        public async Task OnLocksAcquiredAsync(int attempt, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref calls) > 1)
            {
                return;
            }

            held.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>Releases a paused transaction when the test ends, even after a failed assertion.</summary>
    private sealed class Releaser(TaskCompletionSource release) : IDisposable
    {
        public void Dispose() => release.TrySetResult();
    }

    private sealed class LifecycleGate(Func<Task> callback) : ILifecycleAttemptObserver
    {
        public Task BeforeWriteAsync(LifecycleCommand command, int attempt, CancellationToken cancellationToken) => callback();
    }
}
