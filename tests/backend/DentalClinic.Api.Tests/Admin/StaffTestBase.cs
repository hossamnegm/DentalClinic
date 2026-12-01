using System.Net;
using System.Text.Json;
using DentalClinic.Api.Tests.Database;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>EDHR-002A arrangement: staff accounts with exact role sets, created only through the real owner CLI.</summary>
public abstract class StaffTestBase(PostgresDatabaseFixture database) : AdminTestBase(database)
{
    protected const string Blocks = "/api/admin/calendar/blocks";

    protected static Task<(int ExitCode, string Output)> CliAsync(ApiFactory factory, params string[] args) =>
        RunCliAsync(factory, new QueuedSecrets(), args);

    /// <summary>A change command applied with its required confirmation.</summary>
    protected static async Task ApplyAsync(ApiFactory factory, string username, params string[] args)
    {
        var (exit, output) = await CliAsync(factory, [.. args, "--username", username, "--confirm", username]);
        Assert.True(exit == 0, output);
    }

    /// <summary>
    /// Provisions an account holding EXACTLY the given roles (and the optional doctor link). <c>owner</c> is granted
    /// through bootstrap-owner / grant-role, as a real operator would.
    /// </summary>
    protected static async Task AccountAsync(ApiFactory factory, string username, string[] roles, Guid? doctor = null)
    {
        var direct = roles.Where(r => r != "owner").ToArray();
        var initial = direct.Length > 0 ? direct : ["receptionist"];
        var (exit, output) = await RunCliAsync(factory, new QueuedSecrets(AdminPassword, AdminPassword),
            ["provision", "--username", username, "--display-name", "Synthetic Staff", .. initial.SelectMany(r => new[] { "--role", r })]);
        Assert.True(exit == 0, output);
        if (roles.Contains("owner"))
        {
            var bootstrap = await CliAsync(factory, "bootstrap-owner", "--username", username, "--confirm", username);
            if (bootstrap.ExitCode != 0)
            {
                await ApplyAsync(factory, username, "grant-role", "--role", "owner");
            }

            if (direct.Length == 0)
            {
                await ApplyAsync(factory, username, "revoke-role", "--role", "receptionist");
            }
        }

        if (doctor is { } id)
        {
            await ApplyAsync(factory, username, "link-doctor", "--doctor", id.ToString("D"));
        }
    }

    protected static async Task<AdminBrowser> StaffAsync(ApiFactory factory, string username, string[] roles, Guid? doctor = null)
    {
        await AccountAsync(factory, username, roles, doctor);
        return await SignedInAsync(factory, username);
    }

    protected static Task<AdminResponse> WriteAsync(AdminBrowser browser, string path, object body, string? key = null) =>
        browser.SendAsync(HttpMethod.Post, path, body, customize: r => r.Headers.Add("Idempotency-Key", key ?? NewKey()));

    protected static Task<AdminResponse> CreateBlockAsync(
        AdminBrowser browser, Guid doctor, string start = "2030-01-06T10:00", string end = "2030-01-06T10:30", string? key = null) =>
        WriteAsync(browser, Blocks, new { doctorId = doctor, start, end, reason = "Synthetic staff reason" }, key);

    protected static Task<AdminResponse> ReleaseBlockAsync(AdminBrowser browser, Guid block, int version = 1) =>
        WriteAsync(browser, $"{Blocks}/{block}/release", new { expectedVersion = version });

    protected static Task<AdminResponse> StatusAsync(AdminBrowser browser, string reference, string status, int version, string? key = null) =>
        WriteAsync(browser, $"/api/admin/appointments/{reference}/status", new { status, expectedVersion = version }, key);

    protected async Task<string> PublicBookingAsync(ApiFactory factory, Guid doctor, Guid service, string start = "2030-01-06T09:00:00Z", int phone = 700)
    {
        using var client = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, client, Phone(phone), "Synthetic Hidden Patient");
        var (status, body) = await PostAsync(client, "/api/appointments", Booking(doctor, service, start, token), NewKey());
        Assert.Equal(HttpStatusCode.Created, status);
        return body.RootElement.GetProperty("reference").GetString()!;
    }

    protected static void AssertCode(AdminResponse response, HttpStatusCode status, string? code = null)
    {
        Assert.True(response.Status == status, $"expected {(int)status} {code}, got {(int)response.Status} {response.Body.RootElement}");
        if (code is not null)
        {
            Assert.Equal(code, response.Code);
        }
    }

    protected static List<string> Strings(JsonElement element, string property) =>
        [.. element.GetProperty(property).EnumerateArray().Select(v => v.GetString()!)];

    protected async Task WaitForLockWaitAsync(int waiters = 1)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (await ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") < waiters)
        {
            Assert.True(DateTime.UtcNow < deadline, "Nothing waited on a lock.");
            await Task.Delay(25, Ct);
        }
    }

    protected async Task<List<string>> RowsAsync(string sql)
    {
        await using var connection = await OpenConnectionAsync();
        return await QueryStringsAsync(connection, sql);
    }
}
