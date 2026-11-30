using System.Net;
using DentalClinic.Api.Tests.Database;
using Microsoft.Extensions.DependencyInjection;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>
/// /api/admin/auth/* end to end on the real host and real PostgreSQL: login, generic failures, lockout (also under
/// parallel attempts), rate limiting, cookie flags, idle/absolute expiry, revocation, logout and log hygiene.
/// </summary>
public sealed class AdminAuthApiTests(PostgresDatabaseFixture database) : AdminTestBase(database)
{
    [Fact]
    public async Task Login_succeeds_sets_a_hardened_session_cookie_and_me_returns_the_account_without_secrets()
    {
        await ArrangeEmptyDatabaseAsync();
        var logs = new CapturingLoggerProvider();
        await using var factory = DevFactory(configure: s => s.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logs));
        Assert.Equal(0, (await ProvisionAsync(factory)).ExitCode);
        using var browser = Browser(factory);

        var login = await browser.LoginAsync("  Owner.Test ", AdminPassword); // username is trimmed + case-insensitive

        Assert.Equal(HttpStatusCode.OK, login.Status);
        AssertNoStore(login.Raw);
        Assert.Equal(["calendarBlockScope", "displayName", "linkedDoctorId", "permissions", "roles", "sessionExpiresAtUtc", "username"],
            login.Body.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(AdminUser, login.Body.RootElement.GetProperty("username").GetString());
        Assert.Equal(["clinic_admin"], login.Body.RootElement.GetProperty("roles").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal(Now.UtcDateTime.AddHours(8), login.Body.RootElement.GetProperty("sessionExpiresAtUtc").GetDateTime().ToUniversalTime());

        var sessionCookie = Assert.Single(browser.SetCookieHeaders, h => h.StartsWith("__Host-DentalClinic.Admin=", StringComparison.Ordinal));
        var flags = sessionCookie.ToLowerInvariant();
        Assert.Contains("; secure", flags, StringComparison.Ordinal);
        Assert.Contains("; httponly", flags, StringComparison.Ordinal);
        Assert.Contains("; samesite=strict", flags, StringComparison.Ordinal);
        Assert.Contains("; path=/", flags, StringComparison.Ordinal);
        Assert.DoesNotContain("domain=", flags, StringComparison.Ordinal);
        Assert.DoesNotContain("expires=", flags, StringComparison.Ordinal); // browser-session cookie, never persistent
        var csrfCookie = browser.SetCookieHeaders.First(h => h.StartsWith("__Host-DentalClinic.Csrf=", StringComparison.Ordinal)).ToLowerInvariant();
        Assert.Contains("; secure", csrfCookie, StringComparison.Ordinal);
        Assert.Contains("; httponly", csrfCookie, StringComparison.Ordinal);
        Assert.Contains("; samesite=strict", csrfCookie, StringComparison.Ordinal);

        var me = await browser.GetAsync("/api/admin/auth/me");
        Assert.Equal(HttpStatusCode.OK, me.Status);
        AssertNoStore(me.Raw);
        Assert.Equal(AdminDisplayName, me.Body.RootElement.GetProperty("displayName").GetString());
        Assert.DoesNotContain(AdminPassword, login.Body.RootElement.GetRawText() + me.Body.RootElement.GetRawText(), StringComparison.Ordinal);

        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.staff_sessions WHERE revoked_at_utc IS NULL"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.security_audit_events WHERE event_type = 'login_succeeded'"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM identity_access.staff_accounts WHERE failed_login_count <> 0 OR lockout_end_utc IS NOT NULL"));

        var sessionValue = browser.Cookies["__Host-DentalClinic.Admin"];
        Assert.All(logs.Messages, m =>
        {
            Assert.DoesNotContain(AdminPassword, m, StringComparison.Ordinal);
            Assert.DoesNotContain(sessionValue, m, StringComparison.Ordinal);
            Assert.DoesNotContain(browser.CsrfToken!, m, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Unknown_user_wrong_password_and_disabled_account_get_one_identical_generic_401()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await ProvisionAsync(factory);
        await ProvisionAsync(factory, "disabled.user");
        await RunCliAsync(factory, new QueuedSecrets(), "disable", "--username", "disabled.user");

        var responses = new List<AdminResponse>();
        foreach (var (user, password) in new[] { ("nobody.here", AdminPassword), (AdminUser, AdminPassword + "x"), ("disabled.user", AdminPassword) })
        {
            using var browser = Browser(factory);
            responses.Add(await browser.LoginAsync(user, password));
            Assert.DoesNotContain(browser.SetCookieHeaders, h => h.StartsWith("__Host-DentalClinic.Admin=", StringComparison.Ordinal));
        }

        Assert.All(responses, r =>
        {
            Assert.Equal(HttpStatusCode.Unauthorized, r.Status);
            Assert.Equal("auth.invalid_credentials", r.Code);
            AssertNoStore(r.Raw);
        });
        Assert.Single(responses.Select(r => r.Body.RootElement.GetProperty("detail").GetString() + "|" + r.Body.RootElement.GetProperty("title").GetString()).Distinct());
        Assert.Equal(
            ["login_failed_bad_password", "login_failed_unknown_user", "login_rejected_disabled"],
            await QueryStringsAsync(await OpenConnectionAsync(), "SELECT event_type FROM identity_access.security_audit_events WHERE event_type LIKE 'login%' ORDER BY event_type"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"username\":\"owner.test\"}")]
    [InlineData("{\"username\":\"\",\"password\":\"x\"}")]
    public async Task Malformed_login_requests_are_400_invalid_request(string json)
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        using var browser = Browser(factory);
        await browser.RefreshCsrfAsync();

        var response = await browser.SendAsync(HttpMethod.Post, "/api/admin/auth/login", customize: r =>
            r.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.Status);
        Assert.Equal("auth.invalid_request", response.Code);
    }

    [Fact]
    public async Task Five_wrong_passwords_lock_the_account_even_for_the_right_password_until_the_lockout_ends()
    {
        await ArrangeEmptyDatabaseAsync();
        var clock = new ManualTimeProvider(Now);
        await using var factory = DevFactory(clock);
        await ProvisionAsync(factory);
        using var browser = Browser(factory);

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal("auth.invalid_credentials", (await browser.LoginAsync(AdminUser, "Wrong-password-" + i)).Code);
        }

        var whileLocked = await browser.LoginAsync(AdminUser, AdminPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, whileLocked.Status);
        Assert.Equal("auth.invalid_credentials", whileLocked.Code); // indistinguishable from a wrong password

        clock.Advance(TimeSpan.FromMinutes(14));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.LoginAsync(AdminUser, AdminPassword)).Status);

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(HttpStatusCode.OK, (await browser.LoginAsync(AdminUser, AdminPassword)).Status);
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM identity_access.staff_accounts WHERE failed_login_count <> 0 OR lockout_end_utc IS NOT NULL"));
        Assert.Equal(4, await ScalarAsync("SELECT count(*) FROM identity_access.security_audit_events WHERE event_type = 'login_failed_bad_password'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.security_audit_events WHERE event_type = 'login_locked_out'"));
        Assert.Equal(2, await ScalarAsync("SELECT count(*) FROM identity_access.security_audit_events WHERE event_type = 'login_rejected_locked'"));
    }

    [Fact]
    public async Task Parallel_wrong_password_attempts_are_serialized_and_never_test_more_passwords_than_the_threshold()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory(settings: DevSettings(("IdentityAccess:AdminAuth:LoginRequestsPerMinutePerClient", "120")));
        await ProvisionAsync(factory);
        using var browser = Browser(factory);
        await browser.RefreshCsrfAsync();

        // 20 concurrent wrong guesses: the row lock serializes them, so exactly 4 are verified, the 5th locks the
        // account and the remaining 15 are rejected without any password check. No race can exceed the threshold.
        var results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(i => browser.SendAsync(HttpMethod.Post, "/api/admin/auth/login", new { username = AdminUser, password = "Guess-number-" + i })));

        Assert.All(results, r => Assert.Equal("auth.invalid_credentials", r.Code));
        Assert.Equal(4, await ScalarAsync("SELECT count(*) FROM identity_access.security_audit_events WHERE event_type = 'login_failed_bad_password'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.security_audit_events WHERE event_type = 'login_locked_out'"));
        Assert.Equal(15, await ScalarAsync("SELECT count(*) FROM identity_access.security_audit_events WHERE event_type = 'login_rejected_locked'"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SendAsync(HttpMethod.Post, "/api/admin/auth/login", new { username = AdminUser, password = AdminPassword })).Status);
    }

    [Fact]
    public async Task Login_is_rate_limited_per_client_with_a_429_problem()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory(settings: DevSettings(("IdentityAccess:AdminAuth:LoginRequestsPerMinutePerClient", "3")));
        using var browser = Browser(factory);
        await browser.RefreshCsrfAsync();

        var statuses = new List<AdminResponse>();
        for (var i = 0; i < 4; i++)
        {
            statuses.Add(await browser.SendAsync(HttpMethod.Post, "/api/admin/auth/login", new { username = "nobody.here", password = "Whatever-password" }));
        }

        Assert.All(statuses.Take(3), r => Assert.Equal(HttpStatusCode.Unauthorized, r.Status));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[3].Status);
        Assert.Equal("rate_limit.exceeded", statuses[3].Code);
    }

    [Fact]
    public async Task An_idle_session_expires_and_is_revoked_server_side_even_though_the_cookie_is_still_valid()
    {
        await ArrangeEmptyDatabaseAsync();
        var clock = new ManualTimeProvider(Now);
        await using var factory = DevFactory(clock);
        await ProvisionAsync(factory);
        using var browser = await SignedInAsync(factory);

        clock.Advance(TimeSpan.FromMinutes(29));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/admin/auth/me")).Status); // activity slides idle expiry
        clock.Advance(TimeSpan.FromMinutes(29));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/admin/auth/me")).Status);

        clock.Advance(TimeSpan.FromMinutes(31));
        var expired = await browser.GetAsync("/api/admin/auth/me");

        Assert.Equal(HttpStatusCode.Unauthorized, expired.Status);
        Assert.Equal("auth.unauthenticated", expired.Code);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.staff_sessions WHERE revoked_reason = 'invalid_or_expired'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.security_audit_events WHERE event_type = 'session_rejected'"));
    }

    [Fact]
    public async Task The_absolute_lifetime_ends_an_active_session()
    {
        await ArrangeEmptyDatabaseAsync();
        var clock = new ManualTimeProvider(Now);
        await using var factory = DevFactory(clock, DevSettings(("IdentityAccess:AdminAuth:AbsoluteLifetimeHours", "1"), ("IdentityAccess:AdminAuth:IdleTimeoutMinutes", "45")));
        await ProvisionAsync(factory);
        using var browser = await SignedInAsync(factory);

        clock.Advance(TimeSpan.FromMinutes(40));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/admin/auth/me")).Status);
        clock.Advance(TimeSpan.FromMinutes(21)); // idle would allow it, absolute (60 min) does not

        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/admin/auth/me")).Status);
    }

    [Theory]
    [InlineData("revoke-sessions")]
    [InlineData("disable")]
    public async Task Owner_revocation_and_disable_take_effect_on_the_next_request(string command)
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await ProvisionAsync(factory);
        using var first = await SignedInAsync(factory);
        using var second = await SignedInAsync(factory);

        Assert.Equal(0, (await RunCliAsync(factory, new QueuedSecrets(), command, "--username", AdminUser)).ExitCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await first.GetAsync("/api/admin/auth/me")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync("/api/admin/appointments")).Status);
        var again = await Browser(factory).LoginAsync(AdminUser, AdminPassword);
        Assert.Equal(command == "disable" ? HttpStatusCode.Unauthorized : HttpStatusCode.OK, again.Status);
    }

    /// <summary>Sends the SAME captured cookies every time (a real browser would drop them after the first 401).</summary>
    private static async Task<HttpStatusCode> ReplayAsync(AdminBrowser browser, IReadOnlyDictionary<string, string> cookies)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/admin/auth/me");
        request.Headers.Add("Cookie", string.Join("; ", cookies.Select(c => $"{c.Key}={c.Value}")));
        using var response = await browser.Client.SendAsync(request, Ct);
        return response.StatusCode;
    }

    private async Task<string> AuditSnapshotAsync()
    {
        await using var connection = await OpenConnectionAsync();
        return string.Join(",", await QueryStringsAsync(connection,
            "SELECT event_type || ':' || count(*) FROM identity_access.security_audit_events GROUP BY event_type ORDER BY event_type"));
    }

    [Fact]
    public async Task Replaying_a_logged_out_cookie_many_times_writes_nothing_and_stays_unauthorized()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await ProvisionAsync(factory);
        using var browser = await SignedInAsync(factory);
        var stolen = new Dictionary<string, string>(browser.Cookies, StringComparer.Ordinal);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.LogoutAsync()).Status);
        var auditAfterLogout = await AuditSnapshotAsync();
        var sessionAfterLogout = await QueryStringsAsync(await OpenConnectionAsync(), "SELECT revoked_reason || '|' || revoked_at_utc::text FROM identity_access.staff_sessions");

        var sequential = new List<HttpStatusCode>();
        for (var i = 0; i < 12; i++)
        {
            sequential.Add(await ReplayAsync(browser, stolen));
        }

        var concurrent = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => ReplayAsync(browser, stolen)));

        Assert.All(sequential.Concat(concurrent), s => Assert.Equal(HttpStatusCode.Unauthorized, s));
        Assert.Equal(auditAfterLogout, await AuditSnapshotAsync()); // no new audit rows
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM identity_access.security_audit_events WHERE event_type = 'session_rejected'"));
        Assert.Equal(sessionAfterLogout, await QueryStringsAsync(await OpenConnectionAsync(), "SELECT revoked_reason || '|' || revoked_at_utc::text FROM identity_access.staff_sessions"));
    }

    [Fact]
    public async Task An_expired_session_replayed_sequentially_and_concurrently_is_revoked_and_audited_exactly_once()
    {
        await ArrangeEmptyDatabaseAsync();
        var clock = new ManualTimeProvider(Now);
        await using var factory = DevFactory(clock);
        await ProvisionAsync(factory);
        using var browser = await SignedInAsync(factory);
        var cookies = new Dictionary<string, string>(browser.Cookies, StringComparer.Ordinal);
        clock.Advance(TimeSpan.FromMinutes(31)); // idle timeout passed; the row is still "active" until first seen

        // First wave concurrently (they race for the active → revoked transition), then sequential replays.
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => ReplayAsync(browser, cookies)));
        var sequential = new List<HttpStatusCode>();
        for (var i = 0; i < 10; i++)
        {
            sequential.Add(await ReplayAsync(browser, cookies));
        }

        Assert.All(concurrent.Concat(sequential), s => Assert.Equal(HttpStatusCode.Unauthorized, s));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.security_audit_events WHERE event_type = 'session_rejected'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.staff_sessions WHERE revoked_reason = 'invalid_or_expired' AND revoked_at_utc IS NOT NULL"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.security_audit_events e JOIN identity_access.staff_sessions s ON s.id = e.session_id WHERE e.event_type = 'session_rejected'"));
    }

    /// <summary>Waits until at least <paramref name="count"/> backends of the test database wait on a row lock.</summary>
    private async Task<long> WaitForLockWaitersAsync(int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        long waiting = 0;
        while (DateTime.UtcNow < deadline)
        {
            waiting = await ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'");
            if (waiting >= count)
            {
                break;
            }

            await Task.Delay(25, Ct);
        }

        return waiting;
    }

    [Fact]
    public async Task Concurrent_requests_that_all_saw_an_expired_session_as_active_revoke_and_audit_it_exactly_once()
    {
        await ArrangeEmptyDatabaseAsync();
        var clock = new ManualTimeProvider(Now);
        await using var factory = DevFactory(clock);
        await ProvisionAsync(factory);
        using var browser = await SignedInAsync(factory);
        var cookies = new Dictionary<string, string>(browser.Cookies, StringComparer.Ordinal);
        clock.Advance(TimeSpan.FromMinutes(31));

        // Hold the session row lock: every request reads the row as NOT revoked (plain reads are not blocked) and
        // then queues on its revoking UPDATE. Releasing the lock lets them race; only one may win the transition.
        await using var holder = await OpenConnectionAsync();
        await using var transaction = await holder.BeginTransactionAsync(Ct);
        await using (var lockRow = new Npgsql.NpgsqlCommand("SELECT id FROM identity_access.staff_sessions FOR UPDATE", holder, transaction))
        {
            await lockRow.ExecuteScalarAsync(Ct);
        }

        var requests = Enumerable.Range(0, 10).Select(_ => ReplayAsync(browser, cookies)).ToList();
        var blocked = await WaitForLockWaitersAsync(10);
        await transaction.CommitAsync(Ct);
        var results = await Task.WhenAll(requests);

        Assert.True(blocked >= 10, $"only {blocked} requests were blocked on the session row");
        Assert.All(results, s => Assert.Equal(HttpStatusCode.Unauthorized, s));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.security_audit_events WHERE event_type = 'session_rejected'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.staff_sessions WHERE revoked_reason = 'invalid_or_expired'"));
    }

    [Fact]
    public async Task An_already_revoked_session_is_rejected_without_writing_or_waiting_on_the_session_row()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await ProvisionAsync(factory);
        using var browser = await SignedInAsync(factory);
        var stolen = new Dictionary<string, string>(browser.Cookies, StringComparer.Ordinal);
        await browser.LogoutAsync();

        // A replay must never modify (and so never lock) a revoked row: it answers at once even while the row is locked.
        await using var holder = await OpenConnectionAsync();
        await using var transaction = await holder.BeginTransactionAsync(Ct);
        await using (var lockRow = new Npgsql.NpgsqlCommand("SELECT id FROM identity_access.staff_sessions FOR UPDATE", holder, transaction))
        {
            await lockRow.ExecuteScalarAsync(Ct);
        }

        var replay = ReplayAsync(browser, stolen);
        var finished = await Task.WhenAny(replay, Task.Delay(TimeSpan.FromSeconds(5), Ct));
        await transaction.RollbackAsync(Ct);

        Assert.Same(replay, finished);
        Assert.Equal(HttpStatusCode.Unauthorized, await replay);
    }

    [Fact]
    public async Task A_disabled_accounts_already_revoked_sessions_are_not_audited_again_on_replay()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await ProvisionAsync(factory);
        using var browser = await SignedInAsync(factory);
        var cookies = new Dictionary<string, string>(browser.Cookies, StringComparer.Ordinal);
        await RunCliAsync(factory, new QueuedSecrets(), "disable", "--username", AdminUser); // revokes every session row
        var before = await AuditSnapshotAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => ReplayAsync(browser, cookies)));

        Assert.All(results, s => Assert.Equal(HttpStatusCode.Unauthorized, s));
        Assert.Equal(before, await AuditSnapshotAsync());
    }

    [Fact]
    public async Task A_rotated_security_stamp_alone_invalidates_sessions_whose_rows_are_not_revoked()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await ProvisionAsync(factory);
        using var browser = await SignedInAsync(factory);

        // Any future code path that rotates the stamp (role change, …) must end sessions even if it forgets the rows.
        await ExecuteAsync("UPDATE identity_access.staff_accounts SET security_stamp = 'rotated-out-of-band'");

        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/admin/auth/me")).Status);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.staff_sessions WHERE revoked_reason = 'invalid_or_expired'"));
    }

    [Fact]
    public async Task Password_reset_signs_out_existing_sessions_and_only_the_new_password_works()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await ProvisionAsync(factory);
        using var browser = await SignedInAsync(factory);
        var newPassword = "Nw!" + AdminPassword[3..] + "Q7";

        Assert.Equal(0, (await RunCliAsync(factory, new QueuedSecrets(newPassword, newPassword), "reset-password", "--username", AdminUser)).ExitCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/admin/auth/me")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Browser(factory).LoginAsync(AdminUser, AdminPassword)).Status);
        Assert.Equal(HttpStatusCode.OK, (await Browser(factory).LoginAsync(AdminUser, newPassword)).Status);
    }

    [Fact]
    public async Task Logout_revokes_the_session_so_a_copied_cookie_cannot_be_replayed()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await ProvisionAsync(factory);
        using var browser = await SignedInAsync(factory);
        var stolen = new Dictionary<string, string>(browser.Cookies, StringComparer.Ordinal);

        var logout = await browser.LogoutAsync();

        Assert.Equal(HttpStatusCode.NoContent, logout.Status);
        AssertNoStore(logout.Raw);
        Assert.Contains(browser.SetCookieHeaders, h => h.StartsWith("__Host-DentalClinic.Admin=;", StringComparison.Ordinal));
        Assert.False(browser.Cookies.ContainsKey("__Host-DentalClinic.Admin"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/admin/auth/me")).Status);

        using var attacker = Browser(factory);
        foreach (var (name, value) in stolen)
        {
            attacker.Cookies[name] = value;
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await attacker.GetAsync("/api/admin/auth/me")).Status);
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.staff_sessions WHERE revoked_reason = 'logout'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM identity_access.security_audit_events WHERE event_type = 'logout'"));
    }

    [Fact]
    public async Task Audit_events_hold_no_passwords_tokens_usernames_or_patient_data()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await ProvisionAsync(factory);
        using var browser = await SignedInAsync(factory);
        await Browser(factory).LoginAsync("nobody.here", "Some-other-password");
        await browser.LogoutAsync();

        await using var connection = await OpenConnectionAsync();
        Assert.Equal(["event_type", "id", "occurred_at_utc", "session_id", "staff_account_id"],
            await QueryStringsAsync(connection, "SELECT column_name FROM information_schema.columns WHERE table_schema = 'identity_access' AND table_name = 'security_audit_events' ORDER BY column_name"));
        var dump = string.Join("|", await QueryStringsAsync(connection, "SELECT row_to_json(e)::text FROM identity_access.security_audit_events e"));
        Assert.DoesNotContain(AdminPassword, dump, StringComparison.Ordinal);
        Assert.DoesNotContain("nobody.here", dump, StringComparison.Ordinal);
        Assert.DoesNotContain(AdminUser, dump, StringComparison.Ordinal);
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM identity_access.staff_accounts WHERE password_hash LIKE '%{AdminPassword}%'"));
    }
}
