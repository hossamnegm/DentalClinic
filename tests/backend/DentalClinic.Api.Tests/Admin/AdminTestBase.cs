using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using DentalClinic.Api.Tests.Booking;
using DentalClinic.Api.Tests.Database;
using DentalClinic.Modules.IdentityAccess.Cli;
using Microsoft.AspNetCore.Mvc.Testing;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>
/// Shared arrangement for admin tests: accounts are created ONLY through the real owner CLI (there is no seed and no
/// HTTP provisioning), with a random password generated per test run (never a committed credential).
/// </summary>
public abstract class AdminTestBase(PostgresDatabaseFixture database) : BookingFlowTestBase(database)
{
    protected const string AdminUser = "owner.test";
    protected const string AdminDisplayName = "Test Owner";

    /// <summary>Random per run; satisfies the password policy (length, variety, no forbidden words).</summary>
    protected static readonly string AdminPassword = "Kv#" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', 'x').Replace('/', 'y');

    protected static async Task<(int ExitCode, string Output)> RunCliAsync(ApiFactory factory, ISecretReader secrets, params string[] args)
    {
        using var output = new StringWriter();
        var exit = await AdminCli.RunAsync(["admin", .. args], factory.Services, secrets, output, Ct);
        return (exit, output.ToString());
    }

    protected static Task<(int ExitCode, string Output)> ProvisionAsync(ApiFactory factory, string username = AdminUser, string? password = null) =>
        RunCliAsync(factory, new QueuedSecrets(password ?? AdminPassword, password ?? AdminPassword),
            "provision", "--username", username, "--display-name", AdminDisplayName);

    /// <summary>An HTTP client with its own explicit cookie jar, so tests can inspect, steal and replay cookies.</summary>
    protected static AdminBrowser Browser(ApiFactory factory) =>
        new(factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false, BaseAddress = ApiFactory.BaseAddress }));

    /// <summary>Provisions the admin (if needed is the caller's job) and returns a signed-in browser.</summary>
    protected static async Task<AdminBrowser> SignedInAsync(ApiFactory factory, string username = AdminUser, string? password = null)
    {
        var browser = Browser(factory);
        var login = await browser.LoginAsync(username, password ?? AdminPassword);
        Assert.Equal(HttpStatusCode.OK, login.Status);
        return browser;
    }

    protected static void AssertNoStore(HttpResponseMessage response) =>
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.Ordinal);
}

/// <summary>Secrets typed at the CLI prompts, in order.</summary>
public sealed class QueuedSecrets(params string?[] secrets) : ISecretReader
{
    private readonly Queue<string?> queue = new(secrets);

    public List<string> Prompts { get; } = [];

    public string? ReadSecret(string prompt)
    {
        Prompts.Add(prompt);
        return queue.Count > 0 ? queue.Dequeue() : null;
    }
}

public sealed record AdminResponse(HttpStatusCode Status, JsonDocument Body, HttpResponseMessage Raw)
{
    public string? Code => Body.RootElement.ValueKind == JsonValueKind.Object && Body.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
}

/// <summary>
/// A same-origin browser: keeps cookies itself (as a browser would for https://localhost), sends <c>Origin</c> and
/// <c>Sec-Fetch-Site: same-origin</c> on writes and holds the antiforgery request token in memory.
/// </summary>
public sealed class AdminBrowser(HttpClient client) : IDisposable
{
    public const string Origin = "https://localhost";

    public Dictionary<string, string> Cookies { get; } = new(StringComparer.Ordinal);

    public List<string> SetCookieHeaders { get; } = [];

    public string? CsrfToken { get; set; }

    public HttpClient Client => client;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async Task<string> RefreshCsrfAsync()
    {
        var response = await SendAsync(HttpMethod.Get, "/api/admin/auth/csrf");
        Assert.Equal(HttpStatusCode.OK, response.Status);
        CsrfToken = response.Body.RootElement.GetProperty("token").GetString()!;
        return CsrfToken;
    }

    /// <summary>Real browser order: fetch a token, log in, then fetch a token bound to the new identity.</summary>
    public async Task<AdminResponse> LoginAsync(string username, string password)
    {
        await RefreshCsrfAsync();
        var response = await SendAsync(HttpMethod.Post, "/api/admin/auth/login", new { username, password });
        if (response.Status == HttpStatusCode.OK)
        {
            await RefreshCsrfAsync();
        }

        return response;
    }

    public Task<AdminResponse> LogoutAsync() => SendAsync(HttpMethod.Post, "/api/admin/auth/logout");

    public Task<AdminResponse> GetAsync(string path) => SendAsync(HttpMethod.Get, path);

    public async Task<AdminResponse> SendAsync(
        HttpMethod method, string path, object? body = null, bool withCsrf = true, string? origin = Origin, string? fetchSite = "same-origin",
        Action<HttpRequestMessage>? customize = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (Cookies.Count > 0)
        {
            request.Headers.Add("Cookie", string.Join("; ", Cookies.Select(c => $"{c.Key}={c.Value}")));
        }

        if (method != HttpMethod.Get)
        {
            if (withCsrf && CsrfToken is not null)
            {
                request.Headers.Add("X-CSRF-TOKEN", CsrfToken);
            }

            if (origin is not null)
            {
                request.Headers.Add("Origin", origin);
            }
        }

        if (fetchSite is not null)
        {
            request.Headers.Add("Sec-Fetch-Site", fetchSite);
        }

        customize?.Invoke(request);
        var response = await client.SendAsync(request, Ct);
        if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (var header in setCookies)
            {
                SetCookieHeaders.Add(header);
                var pair = header.Split(';', 2)[0];
                var name = pair[..pair.IndexOf('=', StringComparison.Ordinal)];
                var value = pair[(name.Length + 1)..];
                var expired = header.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase);
                if (expired || value.Length == 0)
                {
                    Cookies.Remove(name);
                }
                else
                {
                    Cookies[name] = value;
                }
            }
        }

        var text = await response.Content.ReadAsStringAsync(Ct);
        return new AdminResponse(response.StatusCode, JsonDocument.Parse(text.Length == 0 ? "{}" : text), response);
    }

    public void Dispose() => client.Dispose();
}
