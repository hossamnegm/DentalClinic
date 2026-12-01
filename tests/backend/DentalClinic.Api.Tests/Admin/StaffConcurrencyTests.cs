using System.Net;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Booking.Features.AdminBookingSettings;
using DentalClinic.Modules.Booking.Features.AdminCalendarBlocks;
using DentalClinic.Modules.Clinic.Features.Admin;
using DentalClinic.Modules.IdentityAccess.Auth;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>
/// EDHR-002A races (Issue #39, requirements 3-4), made deterministic with PostgreSQL row locks and test seams: one
/// consistent session/permission read per request, configuration writes revalidated in their own transaction, and
/// logout serialized with staff writes.
/// </summary>
public sealed class StaffConcurrencyTests(PostgresDatabaseFixture database) : StaffTestBase(database)
{
    private const string Settings = "/api/admin/booking-settings";
    private const string Report = "/api/admin/reports/appointments";

    private static readonly object NewSettings = new { slotIncrementMinutes = 20, minimumLeadTimeMinutes = 90, maximumDaysAhead = 45, expectedVersion = 1 };

    [Fact]
    public async Task A_role_granted_between_the_session_and_role_reads_never_reaches_the_old_cookie()
    {
        await ArrangeEmptyDatabaseAsync();
        var observer = new PausingSessionReads();
        await using var factory = DevFactory(configure: s => s.Replace(ServiceDescriptor.Singleton<ISessionReadObserver>(observer)));
        using var reception = await StaffAsync(factory, "reception.only", ["receptionist"]);

        observer.Armed = true;
        var request = reception.GetAsync(Report);
        await observer.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await ApplyAsync(factory, "reception.only", "grant-role", "--role", "clinic_admin");
        observer.Continue.SetResult();

        // The in-flight request sees the state before the grant; the cookie is stale for every later one.
        AssertCode(await request, HttpStatusCode.Forbidden, "auth.forbidden");
        AssertCode(await reception.GetAsync(Report), HttpStatusCode.Unauthorized, "auth.unauthenticated");
        using var again = await SignedInAsync(factory, "reception.only");
        AssertCode(await again.GetAsync(Report), HttpStatusCode.OK);
    }

    /// <summary>
    /// The access change holds the account row before the request starts its command, and commits while the request waits:
    /// the request passed the checks at its start with the old, still committed state.
    /// </summary>
    [Theory]
    [InlineData("create")]
    [InlineData("replay")]
    [InlineData("deactivate")]
    [InlineData("settings")]
    public async Task Configuration_access_revoked_before_the_command_commits_refuses_the_write(string command)
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync("Synthetic Doctor");
        await using var factory = DevFactory();
        using var admin = await StaffAsync(factory, "admin.only", ["clinic_admin"]);
        var key = NewKey();
        Task<AdminResponse> Send() => command switch
        {
            "deactivate" => admin.SendAsync(HttpMethod.Post, $"/api/admin/doctors/{doctor}/deactivate", new { expectedVersion = 1 }),
            "settings" => admin.SendAsync(HttpMethod.Put, Settings, NewSettings),
            _ => WriteAsync(admin, "/api/admin/doctors", new { name = "Synthetic New Doctor" }, key),
        };
        if (command == "replay")
        {
            AssertCode(await Send(), HttpStatusCode.Created);
        }

        var before = await ConfigurationAsync();
        Task<AdminResponse> request;
        await using (var blocker = await OpenConnectionAsync())
        {
            await using var change = await blocker.BeginTransactionAsync(Ct);
            await LockAccountAsync(blocker);
            request = Send();
            await WaitForLockWaitAsync();
            await ExecuteAsync(blocker, "UPDATE identity_access.staff_role_assignments SET revoked_at_utc = granted_at_utc, revoked_by = 'host_operator'");
            await ExecuteAsync(blocker, "UPDATE identity_access.staff_accounts SET security_stamp = 'rotated'");
            await change.CommitAsync(Ct);
        }

        AssertCode(await request, HttpStatusCode.Forbidden, "auth.forbidden");
        Assert.Equal(before, await ConfigurationAsync());
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.access_audit WHERE outcome = 'denied'"));
    }

    [Theory]
    [InlineData("clinic")]
    [InlineData("settings")]
    public async Task A_role_revocation_waits_for_a_configuration_command_that_already_revalidated(string command)
    {
        await ArrangeEmptyDatabaseAsync();
        var observer = new PausingCommands();
        await using var factory = DevFactory(configure: s =>
        {
            s.Replace(ServiceDescriptor.Singleton<IClinicAdminObserver>(observer));
            s.Replace(ServiceDescriptor.Singleton<IBookingSettingsObserver>(observer));
        });
        using var admin = await StaffAsync(factory, "admin.only", ["clinic_admin"]);

        var request = command == "clinic"
            ? WriteAsync(admin, "/api/admin/doctors", new { name = "Synthetic New Doctor" })
            : admin.SendAsync(HttpMethod.Put, Settings, NewSettings);
        await observer.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var revoke = Task.Run(() => ApplyAsync(factory, "admin.only", "revoke-role", "--role", "clinic_admin"), Ct);
        await WaitForLockWaitAsync();
        Assert.False(revoke.IsCompleted);
        observer.Continue.SetResult();

        AssertCode(await request, command == "clinic" ? HttpStatusCode.Created : HttpStatusCode.OK);
        await revoke;
        AssertCode(await admin.GetAsync(Settings), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Logout_waits_for_a_write_that_already_revalidated()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync("Synthetic Doctor");
        var observer = new PausingCommands();
        await using var factory = DevFactory(configure: s => s.Replace(ServiceDescriptor.Singleton<ICalendarBlockObserver>(observer)));
        using var admin = await StaffAsync(factory, "admin.only", ["clinic_admin"]);

        var write = CreateBlockAsync(admin, doctor);
        await observer.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var logout = admin.LogoutAsync();
        await WaitForLockWaitAsync();
        Assert.False(logout.IsCompleted);
        observer.Continue.SetResult();

        AssertCode(await write, HttpStatusCode.Created);
        AssertCode(await logout, HttpStatusCode.NoContent);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM booking.calendar_blocks"));
    }

    /// <summary>
    /// Logout holds the account row (and is itself held on the session row) while the write asks for it. The write must
    /// see the revocation once it gets the lock, although logout never updates the account row.
    /// </summary>
    [Fact]
    public async Task A_write_that_waits_behind_a_logout_is_refused_and_changes_nothing()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync("Synthetic Doctor");
        await using var factory = DevFactory();
        using var admin = await StaffAsync(factory, "admin.only", ["clinic_admin"]);
        var staffId = (await RowsAsync("SELECT id::text FROM identity_access.staff_accounts")).Single();
        var key = NewKey();

        await using var keyHolder = await OpenConnectionAsync();
        await using var keyHeld = await keyHolder.BeginTransactionAsync(Ct);
        await ExecuteAsync(keyHolder, "SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", ("key", $"block-op:{Guid.Parse(staffId):N}:{key}"));
        var write = CreateBlockAsync(admin, doctor, key: key); // authenticated, then held before its revalidation
        await WaitForLockWaitAsync();

        await using var sessionHolder = await OpenConnectionAsync();
        await using var sessionHeld = await sessionHolder.BeginTransactionAsync(Ct);
        await ExecuteAsync(sessionHolder, "SELECT 1 FROM identity_access.staff_sessions FOR UPDATE");
        var logout = admin.LogoutAsync(); // takes the account row, waits for the session row
        await WaitForLockWaitAsync(2);

        await keyHeld.CommitAsync(Ct); // the write now waits for the account row behind the logout
        await WaitForLockWaitAsync(2);
        await sessionHeld.CommitAsync(Ct);

        AssertCode(await logout, HttpStatusCode.NoContent);
        AssertCode(await write, HttpStatusCode.Forbidden, "auth.forbidden");
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM booking.calendar_blocks"));
    }

    [Fact]
    public async Task A_logout_completed_before_the_revalidation_refuses_the_write_and_concurrent_logouts_count_once()
    {
        await ArrangeEmptyDatabaseAsync();
        var doctor = await InsertDoctorAsync("Synthetic Doctor");
        await using var factory = DevFactory();
        using var admin = await StaffAsync(factory, "admin.only", ["clinic_admin"]);
        var staffId = (await RowsAsync("SELECT id::text FROM identity_access.staff_accounts")).Single();
        var key = NewKey();

        await using var keyHolder = await OpenConnectionAsync();
        await using var keyHeld = await keyHolder.BeginTransactionAsync(Ct);
        await ExecuteAsync(keyHolder, "SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", ("key", $"block-op:{Guid.Parse(staffId):N}:{key}"));
        var write = CreateBlockAsync(admin, doctor, key: key);
        await WaitForLockWaitAsync();

        Task<AdminResponse>[] logouts;
        await using (var accountHolder = await OpenConnectionAsync())
        {
            await using var accountHeld = await accountHolder.BeginTransactionAsync(Ct);
            await LockAccountAsync(accountHolder);
            logouts = [admin.LogoutAsync(), admin.LogoutAsync()];
            await WaitForLockWaitAsync(3);
            await accountHeld.CommitAsync(Ct);
        }

        foreach (var logout in logouts)
        {
            AssertCode(await logout, HttpStatusCode.NoContent);
        }

        await keyHeld.CommitAsync(Ct);
        AssertCode(await write, HttpStatusCode.Forbidden, "auth.forbidden");
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM booking.calendar_blocks"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.security_audit_events WHERE event_type = 'logout'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.staff_sessions WHERE revoked_reason = 'logout'"));
    }

    /// <summary>The conflict stays; individual references and times need appointments.read.</summary>
    [Fact]
    public async Task A_booking_conflict_shows_appointment_details_only_to_a_caller_who_may_read_appointments()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        await using var factory = DevFactory();
        var reference = await PublicBookingAsync(factory, doctor, service);
        using var owner = await StaffAsync(factory, "owner.only", ["owner"]);
        using var ownerReception = await StaffAsync(factory, "owner.reception", ["owner", "receptionist"]);

        foreach (var path in new[] { $"/api/admin/doctors/{doctor}/deactivate", $"/api/admin/services/{service}/deactivate" })
        {
            var limited = await owner.SendAsync(HttpMethod.Post, path, new { expectedVersion = 1 });
            AssertCode(limited, HttpStatusCode.Conflict, "clinic.change_affects_bookings");
            Assert.Equal(1, limited.Body.RootElement.GetProperty("affectedAppointments").GetInt32());
            Assert.False(limited.Body.RootElement.TryGetProperty("references", out _));
            Assert.False(limited.Body.RootElement.TryGetProperty("earliestStartAtUtc", out _));
            Assert.DoesNotContain(reference, limited.Body.RootElement.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain("2030-01-06", limited.Body.RootElement.GetRawText(), StringComparison.Ordinal);

            var full = await ownerReception.SendAsync(HttpMethod.Post, path, new { expectedVersion = 1 });
            AssertCode(full, HttpStatusCode.Conflict, "clinic.change_affects_bookings");
            Assert.Equal([reference], Strings(full.Body.RootElement, "references"));
            Assert.True(full.Body.RootElement.TryGetProperty("earliestStartAtUtc", out _));
        }
    }

    private static Task LockAccountAsync(NpgsqlConnection connection) =>
        ExecuteAsync(connection, "SELECT 1 FROM identity_access.staff_accounts FOR UPDATE");

    private async Task<string> ConfigurationAsync() => string.Join('\n', await RowsAsync(
        "SELECT concat(name, '|', is_active::text, '|', version::text) FROM clinic.doctors " +
        "UNION ALL SELECT concat(slot_increment_minutes::text, '|', version::text) FROM booking.booking_policy ORDER BY 1"));

    private sealed class PausingSessionReads : ISessionReadObserver
    {
        private volatile bool armed;

        public bool Armed
        {
            set => armed = value;
        }

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task AfterSessionReadAsync(CancellationToken cancellationToken)
        {
            if (!armed)
            {
                return;
            }

            armed = false; // only the one request under test
            Reached.SetResult();
            await Continue.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }
    }

    private sealed class PausingCommands : IClinicAdminObserver, IBookingSettingsObserver, ICalendarBlockObserver
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task BeforeCommitAsync(string operation, CancellationToken cancellationToken) => PauseAsync(cancellationToken);

        public Task AfterLockAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task BeforeCommitAsync(CancellationToken cancellationToken) => PauseAsync(cancellationToken);

        public Task BeforeCommitAsync(string operation, int attempt, CancellationToken cancellationToken) => PauseAsync(cancellationToken);

        private async Task PauseAsync(CancellationToken cancellationToken)
        {
            Reached.TrySetResult();
            await Continue.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }
    }
}
