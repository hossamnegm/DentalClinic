using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.Notifications.Transports;
using Microsoft.Extensions.DependencyInjection;

namespace DentalClinic.Api.Tests.Booking;

/// <summary>
/// Shared arrangement for OTP and booking tests: the real host in Development with the explicit test-transport opt-in,
/// explicit policies (never the machine's settings) and a controllable clock.
/// </summary>
public abstract class BookingFlowTestBase(PostgresDatabaseFixture database) : DatabaseTestBase(database)
{
    /// <summary>Saturday 2030-01-05 12:00 in Cairo (UTC+2 in January).</summary>
    protected static readonly DateTimeOffset Now = new(2030, 1, 5, 10, 0, 0, TimeSpan.Zero);

    protected const string Sunday = "2030-01-06";

    /// <summary>A random 256-bit OTP HMAC key generated per test run (never a fixed, committed key).</summary>
    protected static readonly string TestOtpKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    protected static Dictionary<string, string?> DevSettings(params (string Key, string? Value)[] overrides)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Notifications:DevelopmentTransport:Enabled"] = "true",
            ["TestPolicy:TimeZoneId"] = "Africa/Cairo",
            ["TestPolicy:SlotIncrementMinutes"] = "30",
            ["TestPolicy:MinimumLeadTimeMinutes"] = "0",
            ["TestPolicy:MaximumDaysAhead"] = "14",
            ["Booking:Appointments:RequestsPerMinutePerClient"] = "200",
            ["Patients:Otp:CodeLifetimeMinutes"] = "5",
            ["Patients:Otp:MaxAttempts"] = "3",
            ["Patients:Otp:ResendCooldownSeconds"] = "60",
            ["Patients:Otp:MaxSendsPerPhonePerHour"] = "3",
            ["Patients:Otp:ProofLifetimeMinutes"] = "15",
            ["Patients:Otp:RequestsPerMinutePerClient"] = "200",
            ["Patients:OtpSecrets:CurrentKeyId"] = "test-k1",
            ["Patients:OtpSecrets:Keys:test-k1"] = TestOtpKey,
        };
        foreach (var (key, value) in overrides)
        {
            settings[key] = value;
        }

        return settings;
    }

    protected ApiFactory DevFactory(
        TimeProvider? clock = null,
        IReadOnlyDictionary<string, string?>? settings = null,
        Action<IServiceCollection>? configure = null) =>
        new("Development", Database.ConnectionString, settings ?? DevSettings(), clock ?? new ManualTimeProvider(Now), configure);

    /// <summary>
    /// Replaces the shared database's booking policy row (version 1) mid-test. Every host on this database sees it at
    /// once: the policy is read fresh per request (MVP-012).
    /// </summary>
    protected void SetPolicy(string timeZoneId = "Africa/Cairo", int slot = 30, int lead = 0, int days = 14) =>
        ApiFactory.ReplacePolicy(Database.ConnectionString, timeZoneId, slot, lead, days);

    protected static DevelopmentMessageInbox Inbox(ApiFactory factory) => factory.Services.GetRequiredService<DevelopmentMessageInbox>();

    protected static async Task<(HttpStatusCode Status, JsonDocument Body)> PostAsync(HttpClient client, string path, object body, string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        using var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response.StatusCode, JsonDocument.Parse(text.Length == 0 ? "{}" : text));
    }

    /// <summary>Full OTP flow through the API, reading the code from the development inbox. Returns the proof token.</summary>
    protected static async Task<string> VerifyPhoneAsync(ApiFactory factory, HttpClient client, string phone, string name = "Test Patient")
    {
        var (sendStatus, sent) = await PostAsync(client, "/api/otp/send", new { phone });
        Assert.Equal(HttpStatusCode.Accepted, sendStatus);
        var challengeId = sent.RootElement.GetProperty("challengeId").GetGuid();
        var code = Inbox(factory).LatestCode(phone, ClockNow(factory))!.Code;

        var (verifyStatus, verified) = await PostAsync(client, "/api/otp/verify", new { challengeId, code, fullName = name });
        Assert.Equal(HttpStatusCode.OK, verifyStatus);
        return verified.RootElement.GetProperty("verificationToken").GetString()!;
    }

    protected static DateTime ClockNow(ApiFactory factory) => factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;

    protected async Task<(Guid Doctor, Guid Service)> SeedBookableAsync(int duration = 30, int buffer = 0, int weekday = 0, string start = "10:00", string end = "12:00")
    {
        var doctor = await InsertDoctorAsync();
        var service = await InsertServiceAsync(duration: duration, buffer: buffer);
        await LinkAsync(doctor, service);
        await InsertWorkingHoursAsync(doctor, weekday, start, end);
        return (doctor, service);
    }

    protected static string NewKey() => Guid.NewGuid().ToString("D");

    /// <summary>A distinct, valid E.164 test number per call (+1555 01xx xxxx, a fictional range).</summary>
    protected static string Phone(int n) => $"+1555010{n:D4}";

    protected static object Booking(Guid doctor, Guid service, string startAtUtc, string token) =>
        new { doctorId = doctor, serviceId = service, startAtUtc, verificationToken = token };

    protected static void AssertProblem((HttpStatusCode Status, JsonDocument Body) response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.Status);
        Assert.Equal(code, response.Body.RootElement.GetProperty("code").GetString());
    }

    protected async Task<long> ScalarAsync(string sql)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = new Npgsql.NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
    }
}
