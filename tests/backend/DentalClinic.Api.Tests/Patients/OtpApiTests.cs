using System.Net;
using DentalClinic.Api.Tests.Booking;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Notifications;
using DentalClinic.Modules.Notifications.Contracts;
using DentalClinic.Modules.Notifications.Transports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DentalClinic.Api.Tests.Patients;

/// <summary>
/// OTP security against real PostgreSQL and the real host: hashing, expiry, attempts, single use, cooldown and
/// limits (also under concurrency), patient de-duplication, fail-closed production and no secrets in logs.
/// </summary>
public sealed class OtpApiTests(PostgresDatabaseFixture database) : BookingFlowTestBase(database)
{
    [Fact]
    public async Task Send_stores_only_a_keyed_mac_and_verify_returns_a_hashed_single_use_proof()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient();

        var send = await PostAsync(client, "/api/otp/send", new { phone = Phone(1) });
        Assert.Equal(HttpStatusCode.Accepted, send.Status);
        Assert.Equal(["challengeId", "codeLength", "expiresAtUtc", "resendAfterSeconds"],
            send.Body.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(6, send.Body.RootElement.GetProperty("codeLength").GetInt32());
        var challengeId = send.Body.RootElement.GetProperty("challengeId").GetGuid();
        var code = Inbox(factory).LatestCode(Phone(1), Now.UtcDateTime)!.Code;
        Assert.Matches("^[0-9]{6}$", code);

        // Only a 32-byte keyed MAC, a 16-byte salt and the key id are stored; the code appears nowhere in the row.
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.otp_challenges WHERE octet_length(code_mac) = 32 AND octet_length(code_salt) = 16 AND key_id = 'test-k1'"));
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM patients.otp_challenges WHERE row_to_json(otp_challenges)::text LIKE '%{code}%'"));

        var verify = await PostAsync(client, "/api/otp/verify", new { challengeId, code, fullName = "  Amal Test  " });
        Assert.Equal(HttpStatusCode.OK, verify.Status);
        var token = verify.Body.RootElement.GetProperty("verificationToken").GetString()!;
        Assert.Matches("^[A-Za-z0-9_-]{43}$", token);
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM patients.verification_proofs WHERE row_to_json(verification_proofs)::text LIKE '%{token}%'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.patients WHERE full_name = 'Amal Test' AND phone_e164 = '" + Phone(1) + "'"));
        Assert.Equal(1, await ScalarAsync("SELECT count(*) FROM patients.otp_challenges WHERE consumed_at_utc IS NOT NULL"));

        // The same challenge can never be verified twice.
        AssertProblem(await PostAsync(client, "/api/otp/verify", new { challengeId, code, fullName = "Amal Test" }),
            HttpStatusCode.UnprocessableEntity, "otp.challenge_unavailable");
    }

    [Fact]
    public async Task Wrong_codes_count_attempts_and_lock_the_challenge_even_for_the_right_code()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient();
        var send = await PostAsync(client, "/api/otp/send", new { phone = Phone(2) });
        var challengeId = send.Body.RootElement.GetProperty("challengeId").GetGuid();
        var code = Inbox(factory).LatestCode(Phone(2), Now.UtcDateTime)!.Code;
        var wrong = code == "000000" ? "111111" : "000000";

        var first = await PostAsync(client, "/api/otp/verify", new { challengeId, code = wrong, fullName = "Test" });
        AssertProblem(first, HttpStatusCode.BadRequest, "otp.code_incorrect");
        Assert.Equal(2, first.Body.RootElement.GetProperty("attemptsRemaining").GetInt32());
        AssertProblem(await PostAsync(client, "/api/otp/verify", new { challengeId, code = wrong, fullName = "Test" }), HttpStatusCode.BadRequest, "otp.code_incorrect");
        AssertProblem(await PostAsync(client, "/api/otp/verify", new { challengeId, code = wrong, fullName = "Test" }), HttpStatusCode.UnprocessableEntity, "otp.challenge_unavailable");

        AssertProblem(await PostAsync(client, "/api/otp/verify", new { challengeId, code, fullName = "Test" }), HttpStatusCode.UnprocessableEntity, "otp.challenge_unavailable");
        Assert.Equal(0, await CountAsync("patients.verification_proofs"));
    }

    [Fact]
    public async Task Expired_codes_are_refused()
    {
        await ArrangeEmptyDatabaseAsync();
        var clock = new ManualTimeProvider(Now);
        await using var factory = DevFactory(clock);
        using var client = factory.CreateClient();
        var send = await PostAsync(client, "/api/otp/send", new { phone = Phone(3) });
        var challengeId = send.Body.RootElement.GetProperty("challengeId").GetGuid();
        var code = Inbox(factory).LatestCode(Phone(3), Now.UtcDateTime)!.Code;

        clock.Advance(TimeSpan.FromMinutes(5));

        AssertProblem(await PostAsync(client, "/api/otp/verify", new { challengeId, code, fullName = "Test" }), HttpStatusCode.UnprocessableEntity, "otp.challenge_unavailable");
    }

    [Fact]
    public async Task Unknown_challenges_and_malformed_input_are_rejected_without_detail()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient();

        AssertProblem(await PostAsync(client, "/api/otp/verify", new { challengeId = Guid.NewGuid(), code = "123456", fullName = "Test" }),
            HttpStatusCode.UnprocessableEntity, "otp.challenge_unavailable");
        foreach (var phone in new[] { "", "0100 000 0000", "+0123456789", "+1234567", "+1234567890123456", "+٢٠١٠٠٠٠٠٠٠٠", "+20 100 000 0000" })
        {
            AssertProblem(await PostAsync(client, "/api/otp/send", new { phone }), HttpStatusCode.BadRequest, "otp.invalid_phone");
        }

        var invalid = await PostAsync(client, "/api/otp/verify", new { challengeId = Guid.Empty, code = "12a456", fullName = "X" });
        AssertProblem(invalid, HttpStatusCode.BadRequest, "otp.invalid_request");
        Assert.Equal(["challengeId", "code", "fullName"],
            invalid.Body.RootElement.GetProperty("errors").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Resend_cooldown_and_hourly_limit_are_enforced_per_phone()
    {
        await ArrangeEmptyDatabaseAsync();
        var clock = new ManualTimeProvider(Now);
        await using var factory = DevFactory(clock);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(client, "/api/otp/send", new { phone = Phone(4) })).Status);
        var tooSoon = await PostAsync(client, "/api/otp/send", new { phone = Phone(4) });
        AssertProblem(tooSoon, HttpStatusCode.TooManyRequests, "otp.resend_too_soon");
        Assert.Equal(60, tooSoon.Body.RootElement.GetProperty("retryAfterSeconds").GetInt32());
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(client, "/api/otp/send", new { phone = Phone(5) })).Status); // other phone unaffected

        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(client, "/api/otp/send", new { phone = Phone(4) })).Status);
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(client, "/api/otp/send", new { phone = Phone(4) })).Status);
        clock.Advance(TimeSpan.FromSeconds(61));
        AssertProblem(await PostAsync(client, "/api/otp/send", new { phone = Phone(4) }), HttpStatusCode.TooManyRequests, "otp.send_limit_reached");
    }

    [Fact]
    public async Task Concurrent_sends_for_one_phone_issue_exactly_one_code()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient();

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => PostAsync(client, "/api/otp/send", new { phone = Phone(6) })));

        Assert.Equal(1, results.Count(r => r.Status == HttpStatusCode.Accepted));
        Assert.All(results.Where(r => r.Status != HttpStatusCode.Accepted), r => AssertProblem(r, HttpStatusCode.TooManyRequests, "otp.resend_too_soon"));
        Assert.Equal(1, await CountAsync("patients.otp_challenges"));
    }

    [Fact]
    public async Task Concurrent_verifications_of_one_challenge_yield_exactly_one_proof()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient();
        var send = await PostAsync(client, "/api/otp/send", new { phone = Phone(7) });
        var challengeId = send.Body.RootElement.GetProperty("challengeId").GetGuid();
        var code = Inbox(factory).LatestCode(Phone(7), Now.UtcDateTime)!.Code;

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            PostAsync(client, "/api/otp/verify", new { challengeId, code, fullName = "Race" })));

        Assert.Equal(1, results.Count(r => r.Status == HttpStatusCode.OK));
        Assert.All(results.Where(r => r.Status != HttpStatusCode.OK), r => AssertProblem(r, HttpStatusCode.UnprocessableEntity, "otp.challenge_unavailable"));
        Assert.Equal(1, await CountAsync("patients.verification_proofs"));
    }

    [Fact]
    public async Task Concurrent_verifications_of_two_challenges_for_one_phone_create_one_patient()
    {
        await ArrangeEmptyDatabaseAsync();
        var clock = new ManualTimeProvider(Now);
        await using var factory = DevFactory(clock);
        using var client = factory.CreateClient();
        var first = await PostAsync(client, "/api/otp/send", new { phone = Phone(8) });
        var firstCode = Inbox(factory).LatestCode(Phone(8), Now.UtcDateTime)!.Code;
        clock.Advance(TimeSpan.FromSeconds(61));
        var second = await PostAsync(client, "/api/otp/send", new { phone = Phone(8) });
        var secondCode = Inbox(factory).LatestCode(Phone(8), clock.GetUtcNow().UtcDateTime)!.Code;

        var results = await Task.WhenAll(
            PostAsync(client, "/api/otp/verify", new { challengeId = first.Body.RootElement.GetProperty("challengeId").GetGuid(), code = firstCode, fullName = "Same Person" }),
            PostAsync(client, "/api/otp/verify", new { challengeId = second.Body.RootElement.GetProperty("challengeId").GetGuid(), code = secondCode, fullName = "Same Person" }));

        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.Equal(1, await CountAsync("patients.patients"));
        Assert.Equal(2, await CountAsync("patients.verification_proofs"));
    }

    [Fact]
    public async Task Per_client_rate_limit_returns_429_problem()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory(settings: DevSettings(("Patients:Otp:RequestsPerMinutePerClient", "3")));
        using var client = factory.CreateClient();

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(client, "/api/otp/send", new { phone = Phone(20 + i) })).Status);
        }

        AssertProblem(await PostAsync(client, "/api/otp/send", new { phone = Phone(30) }), HttpStatusCode.TooManyRequests, "rate_limit.exceeded");
    }

    [Fact]
    public async Task Codes_tokens_and_phone_numbers_never_reach_the_logs()
    {
        await ArrangeEmptyDatabaseAsync();
        var logs = new CapturingLoggerProvider();
        await using var factory = DevFactory(configure: s => s.AddSingleton<ILoggerProvider>(logs));
        using var client = factory.CreateClient();

        var send = await PostAsync(client, "/api/otp/send", new { phone = Phone(40) });
        var challengeId = send.Body.RootElement.GetProperty("challengeId").GetGuid();
        var code = Inbox(factory).LatestCode(Phone(40), Now.UtcDateTime)!.Code;
        await PostAsync(client, "/api/otp/verify", new { challengeId, code = code == "999999" ? "000000" : "999999", fullName = "Secret Name" });
        var verify = await PostAsync(client, "/api/otp/verify", new { challengeId, code, fullName = "Secret Name" });
        var token = verify.Body.RootElement.GetProperty("verificationToken").GetString()!;

        Assert.Contains(logs.Messages, m => m.Contains(challengeId.ToString(), StringComparison.Ordinal)); // logging is active
        Assert.DoesNotContain(logs.Messages, m => m.Contains(code, StringComparison.Ordinal)
                                                 || m.Contains(token, StringComparison.Ordinal)
                                                 || m.Contains(Phone(40), StringComparison.Ordinal)
                                                 || m.Contains("Secret Name", StringComparison.Ordinal));
    }

    // ---- fail closed and no development transport outside Development + opt-in ----

    [Theory]
    [InlineData("Production", "true")]   // opt-in is ignored outside Development
    [InlineData("Staging", "true")]
    [InlineData("Development", "false")] // Development without opt-in
    public async Task Without_an_approved_transport_OTP_fails_closed_and_the_dev_inbox_does_not_exist(string environment, string optIn)
    {
        var settings = DevSettings(("Notifications:DevelopmentTransport:Enabled", optIn));
        await using var factory = new ApiFactory(environment, "Host=unused", settings, new ManualTimeProvider(Now));
        using var client = factory.CreateClient();

        AssertProblem(await PostAsync(client, "/api/otp/send", new { phone = Phone(50) }), HttpStatusCode.ServiceUnavailable, "otp.unavailable");
        AssertProblem(await PostAsync(client, "/api/otp/verify", new { challengeId = Guid.NewGuid(), code = "123456", fullName = "Test" }),
            HttpStatusCode.ServiceUnavailable, "otp.unavailable");
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(client, NotificationsModule.DevelopmentInboxPath, new { phone = Phone(50) })).Status);
        Assert.Null(factory.Services.GetService<DevelopmentMessageInbox>());
        Assert.False(factory.Services.GetRequiredService<IOtpSender>().IsConfigured);
        Assert.False(factory.Services.GetRequiredService<IAppointmentNotificationSender>().IsConfigured);
    }

    [Fact]
    public async Task Missing_OTP_policy_fails_closed_even_with_the_development_transport()
    {
        var settings = DevSettings(("Patients:Otp:MaxAttempts", null));
        await using var factory = new ApiFactory("Development", "Host=unused", settings, new ManualTimeProvider(Now));
        using var client = factory.CreateClient();

        AssertProblem(await PostAsync(client, "/api/otp/send", new { phone = Phone(51) }), HttpStatusCode.ServiceUnavailable, "otp.unavailable");
    }

    [Fact]
    public async Task The_development_inbox_answers_loopback_clients_only()
    {
        await using var factory = DevFactory();
        using var client = factory.CreateClient(); // TestServer requests carry no loopback remote address

        var response = await PostAsync(client, NotificationsModule.DevelopmentInboxPath, new { phone = Phone(52) });

        AssertProblem(response, HttpStatusCode.Forbidden, "dev.loopback_only");
    }
}
