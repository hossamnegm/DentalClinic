using System.Net;
using System.Security.Cryptography;
using System.Text;
using DentalClinic.Api.Tests.Booking;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Notifications.Transports;
using DentalClinic.Modules.Patients.Otp;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DentalClinic.Api.Tests.Patients;

/// <summary>
/// Security regression tests for the server-keyed OTP verifier (architect review P1): a database copy alone cannot
/// recover a code, the key is required (fail closed), keys rotate safely, and key material never leaks.
/// </summary>
public sealed class OtpSecretTests(PostgresDatabaseFixture database) : BookingFlowTestBase(database)
{
    [Fact]
    public async Task A_database_copy_alone_cannot_recover_the_code()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient();
        var send = await PostAsync(client, "/api/otp/send", new { phone = Phone(400) });
        var challengeId = send.Body.RootElement.GetProperty("challengeId").GetGuid();
        var code = Inbox(factory).LatestCode(Phone(400), Now.UtcDateTime)!.Code;

        // Everything an attacker with a database snapshot sees.
        await using var connection = await OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT code_salt, code_mac, key_id FROM patients.otp_challenges WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", challengeId);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        var salt = (byte[])reader[0];
        var mac = (byte[])reader[1];
        Assert.Equal("test-k1", reader.GetString(2)); // only the key id, never the key

        // 1. The previous scheme (unkeyed salted SHA-256) would be recovered by enumerating 10^6 codes: now nothing matches.
        Assert.Null(BruteForce(candidate => Sha256(salt, challengeId, candidate), mac));

        // 2. Guessing the MAC key is hopeless; an attacker with a different (random) key recovers nothing either.
        var wrongKey = RandomNumberGenerator.GetBytes(32);
        Assert.Null(BruteForce(candidate => Hmac(wrongKey, salt, challengeId, candidate), mac));

        // 3. Sanity: with the server's key, the stored value is exactly the MAC of the real code.
        Assert.Equal(mac, Hmac(Convert.FromBase64String(TestOtpKey), salt, challengeId, code));
    }

    [Theory]
    [InlineData(null, null)]                                     // nothing configured
    [InlineData("k1", null)]                                     // current key id without a key
    [InlineData("k1", "c2hvcnQta2V5LW9ubHktMTYtYg==")]            // 16 bytes: too short
    [InlineData("k1", "not base64 at all !!")]                   // not base64
    [InlineData("bad id!", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")] // invalid key id
    public async Task Without_a_valid_server_key_OTP_and_booking_fail_closed(string? currentKeyId, string? key)
    {
        var settings = DevSettings(("Patients:OtpSecrets:CurrentKeyId", currentKeyId), ("Patients:OtpSecrets:Keys:test-k1", null));
        if (currentKeyId is not null && key is not null)
        {
            settings[$"Patients:OtpSecrets:Keys:{currentKeyId}"] = key;
        }

        await using var factory = new ApiFactory("Development", "Host=unused", settings, new ManualTimeProvider(Now));
        using var client = factory.CreateClient();

        var send = await PostAsync(client, "/api/otp/send", new { phone = Phone(401) });
        AssertProblem(send, HttpStatusCode.ServiceUnavailable, "otp.unavailable");
        Assert.DoesNotContain("OtpSecrets", send.Body.RootElement.GetRawText(), StringComparison.Ordinal); // no config details leak
        Assert.Equal("{\"onlineBooking\":false,\"manageBooking\":false}", await client.GetStringAsync("/api/booking/capabilities", Ct));
    }

    [Fact]
    public void Validation_errors_name_settings_but_never_print_key_material()
    {
        var shortKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var secrets = new OtpSecretOptions { CurrentKeyId = "k1", Keys = { ["k1"] = shortKey } };

        var policy = OtpPolicyProvider.Validate(ValidOtp(), secrets, out var errors);

        Assert.Null(policy);
        Assert.Contains(errors, e => e.Contains("Patients:OtpSecrets:Keys:k1", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, e => e.Contains(shortKey, StringComparison.Ordinal));

        var good = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var valid = OtpPolicyProvider.Validate(ValidOtp(), new OtpSecretOptions { CurrentKeyId = "k1", Keys = { ["k1"] = good } }, out _);
        Assert.NotNull(valid);
        Assert.DoesNotContain(good, valid!.KeyRing.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(good, valid.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rotation_keeps_outstanding_codes_valid_while_the_old_key_is_retained_and_retires_them_after()
    {
        await ArrangeEmptyDatabaseAsync();
        var keyA = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var keyB = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        Dictionary<string, string?> Ring(string current, params (string Id, string Key)[] keys)
        {
            var settings = DevSettings(("Patients:OtpSecrets:CurrentKeyId", current));
            settings.Remove("Patients:OtpSecrets:Keys:test-k1");
            foreach (var (id, key) in keys)
            {
                settings[$"Patients:OtpSecrets:Keys:{id}"] = key;
            }

            return settings;
        }

        // Issued under key A.
        await using var before = PostgresDatabaseFixture.BuildServices(Database.ConnectionString, Ring("a", ("a", keyA)), "Development");
        var (first, firstCode) = await SendAsync(before, Phone(402));
        var (second, secondCode) = await SendAsync(before, Phone(403));

        // Rotated: B is current, A retained → A-codes still verify, new challenges use B.
        await using var rotated = PostgresDatabaseFixture.BuildServices(Database.ConnectionString, Ring("b", ("a", keyA), ("b", keyB)), "Development");
        Assert.IsType<OtpVerifyResult.Verified>(await VerifyAsync(rotated, first, firstCode));
        var (third, _) = await SendAsync(rotated, Phone(404));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM patients.otp_challenges WHERE id = '{third}' AND key_id = 'b'"));

        // A removed: outstanding A-codes can no longer be verified (the patient requests a new code).
        await using var retired = PostgresDatabaseFixture.BuildServices(Database.ConnectionString, Ring("b", ("b", keyB)), "Development");
        Assert.IsType<OtpVerifyResult.ChallengeUnavailable>(await VerifyAsync(retired, second, secondCode));
    }

    [Fact]
    public async Task Key_material_never_appears_in_logs_or_responses()
    {
        await ArrangeEmptyDatabaseAsync();
        var logs = new CapturingLoggerProvider();
        await using var factory = DevFactory(configure: s => s.AddSingleton<ILoggerProvider>(logs));
        using var client = factory.CreateClient();

        var send = await PostAsync(client, "/api/otp/send", new { phone = Phone(405) });
        var code = Inbox(factory).LatestCode(Phone(405), Now.UtcDateTime)!.Code;
        var verify = await PostAsync(client, "/api/otp/verify",
            new { challengeId = send.Body.RootElement.GetProperty("challengeId").GetGuid(), code, fullName = "Key Test" });

        Assert.Equal(HttpStatusCode.OK, verify.Status);
        Assert.NotEmpty(logs.Messages);
        Assert.DoesNotContain(logs.Messages, m => m.Contains(TestOtpKey, StringComparison.Ordinal));
        Assert.DoesNotContain(TestOtpKey, send.Body.RootElement.GetRawText() + verify.Body.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_migration_retires_challenges_stored_with_the_old_unkeyed_hash()
    {
        Database.SkipIfUnavailable();
        var connectionString = await Database.CreateDatabaseAsync();
        await using var services = PostgresDatabaseFixture.BuildServices(connectionString);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PatientsDbContext>();
        await db.GetService<IMigrator>().MigrateAsync("20261124074218_InitialPatientsSchema", cancellationToken: Ct);
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(Ct);
            await ExecuteAsync(connection,
                "INSERT INTO patients.otp_challenges (id, phone_e164, code_salt, code_hash, created_at_utc, expires_at_utc, attempt_count, max_attempts) " +
                "VALUES (@id, '+15550100406', @salt, @hash, now(), now() + interval '5 minutes', 0, 5)",
                ("id", Guid.CreateVersion7()), ("salt", RandomNumberGenerator.GetBytes(16)), ("hash", RandomNumberGenerator.GetBytes(32)));
        }

        await db.Database.MigrateAsync(Ct);

        Assert.Equal(1, await ScalarOnAsync(connectionString,
            "SELECT count(*) FROM patients.otp_challenges WHERE key_id = 'legacy-sha256' AND expires_at_utc <= now() AND octet_length(code_mac) = 32"));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
        Assert.False(db.Database.HasPendingModelChanges());
    }

    // ---- helpers ----

    private static async Task<(Guid Challenge, string Code)> SendAsync(ServiceProvider services, string phone)
    {
        await using var scope = services.CreateAsyncScope();
        var sent = Assert.IsType<OtpSendResult.Accepted>(await scope.ServiceProvider.GetRequiredService<OtpService>().SendAsync(phone, Ct));
        var code = services.GetRequiredService<DevelopmentMessageInbox>().LatestCode(phone, DateTime.UtcNow)!.Code;
        return (sent.ChallengeId, code);
    }

    private static async Task<OtpVerifyResult> VerifyAsync(ServiceProvider services, Guid challengeId, string code)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OtpService>().VerifyAsync(challengeId, code, "Rotation Test", Ct);
    }

    private static string? BruteForce(Func<string, byte[]> candidateMac, byte[] stored)
    {
        for (var i = 0; i < 1_000_000; i++)
        {
            var candidate = i.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            if (CryptographicOperations.FixedTimeEquals(candidateMac(candidate), stored))
            {
                return candidate;
            }
        }

        return null;
    }

    private static byte[] Sha256(byte[] salt, Guid challengeId, string code) =>
        SHA256.HashData(Concat(salt, challengeId.ToByteArray(), Encoding.UTF8.GetBytes(code)));

    private static byte[] Hmac(byte[] key, byte[] salt, Guid challengeId, string code) =>
        HMACSHA256.HashData(key, Concat(Encoding.ASCII.GetBytes("dentalclinic.otp.v1\0"), salt, challengeId.ToByteArray(), Encoding.ASCII.GetBytes(code)));

    private static byte[] Concat(params byte[][] parts) => [.. parts.SelectMany(p => p)];

    private static OtpOptions ValidOtp() => new()
    {
        CodeLifetimeMinutes = 5,
        MaxAttempts = 3,
        ResendCooldownSeconds = 60,
        MaxSendsPerPhonePerHour = 3,
        ProofLifetimeMinutes = 15,
        RequestsPerMinutePerClient = 30,
    };

    private static async Task<long> ScalarOnAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
    }
}
