using System.Net;
using DentalClinic.Api.Tests.Database;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace DentalClinic.Api.Tests.Admin;

/// <summary>
/// The admin trust boundary: default-deny on /api/admin, CSRF (token + origin) on every state-changing admin request,
/// no credentialed CORS, no caching, no PII for anonymous callers, and patient OTP proofs never acting as admin auth.
/// </summary>
public sealed class AdminSecurityBoundaryTests(PostgresDatabaseFixture database) : AdminTestBase(database)
{
    private static readonly string[] AnonymousAdminRoutes = ["GET /api/admin/auth/csrf", "POST /api/admin/auth/login"];

    private static List<(string Method, string Route, Endpoint Endpoint)> AdminEndpoints(ApiFactory factory)
    {
        _ = factory.Server;
        return [.. factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith("/api/admin", StringComparison.Ordinal) == true)
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"]).Select(m => (m, e.RoutePattern.RawText!, (Endpoint)e)))];
    }

    [Fact]
    public void Every_admin_endpoint_requires_the_staff_access_policy_except_csrf_and_login()
    {
        using var factory = new ApiFactory("Production");

        var endpoints = AdminEndpoints(factory);

        Assert.NotEmpty(endpoints);
        foreach (var (method, route, endpoint) in endpoints)
        {
            var name = $"{method} {route}";
            var anonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;
            Assert.Equal(AnonymousAdminRoutes.Contains(name), anonymous);
            Assert.Contains(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(), a => a.Policy == "staff_endpoint_access");
        }
    }

    [Fact]
    public async Task Every_protected_admin_endpoint_returns_a_stable_uncached_401_without_data_to_anonymous_callers()
    {
        await ArrangeEmptyDatabaseAsync();
        var (doctor, service) = await SeedBookableAsync();
        await using var factory = DevFactory();
        using var patientClient = factory.CreateClient();
        var token = await VerifyPhoneAsync(factory, patientClient, Phone(500), "Hidden Patient");
        var booked = await PostAsync(patientClient, "/api/appointments", Booking(doctor, service, "2030-01-06T08:00:00Z", token), NewKey());
        var reference = booked.Body.RootElement.GetProperty("reference").GetString()!;
        using var anonymous = Browser(factory);
        await anonymous.RefreshCsrfAsync(); // even WITH a valid anonymous CSRF token

        foreach (var (method, route, _) in AdminEndpoints(factory).Where(e => !AnonymousAdminRoutes.Contains($"{e.Method} {e.Route}")))
        {
            var path = System.Text.RegularExpressions.Regex.Replace(
                route.Replace("{reference}", reference, StringComparison.Ordinal), @"\{[A-Za-z]+(:guid)?\}", Guid.NewGuid().ToString());
            var response = await anonymous.SendAsync(new HttpMethod(method), path);

            Assert.True(response.Status == HttpStatusCode.Unauthorized, $"{method} {path} returned {(int)response.Status}");
            Assert.Equal("auth.unauthenticated", response.Code);
            AssertNoStore(response.Raw);
            Assert.Equal("application/problem+json", response.Raw.Content.Headers.ContentType?.MediaType);
            var text = response.Body.RootElement.GetRawText();
            Assert.DoesNotContain("Hidden Patient", text, StringComparison.Ordinal);
            Assert.DoesNotContain(Phone(500), text, StringComparison.Ordinal);
            Assert.DoesNotContain(reference, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Unknown_admin_paths_are_not_found_or_denied_but_never_leak_data()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        using var anonymous = Browser(factory);

        // EDHR-002C maps POST /api/admin/patients (registration), so a truly unknown path is used here.
        var response = await anonymous.GetAsync("/api/admin/patients/export");

        Assert.True(response.Status is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized);
        AssertNoStore(response.Raw);

        // There is still no list-all: GET on the registration route is refused before anything is read.
        var listAll = await anonymous.GetAsync("/api/admin/patients");
        Assert.True(listAll.Status is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.MethodNotAllowed,
            $"GET /api/admin/patients returned {(int)listAll.Status}");
        Assert.DoesNotContain("items", listAll.Body.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_patient_otp_proof_or_a_forged_cookie_never_authenticates_as_admin()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        using var patientClient = factory.CreateClient();
        var proof = await VerifyPhoneAsync(factory, patientClient, Phone(501));

        using var browser = Browser(factory);
        var asBearer = await browser.SendAsync(HttpMethod.Get, "/api/admin/appointments", customize: r => r.Headers.Add("Authorization", "Bearer " + proof));
        browser.Cookies["__Host-DentalClinic.Admin"] = proof;
        var asCookie = await browser.GetAsync("/api/admin/appointments");
        browser.Cookies["__Host-DentalClinic.Admin"] = "CfDJ8" + new string('A', 200);
        var forged = await browser.GetAsync("/api/admin/auth/me");

        Assert.All([asBearer, asCookie, forged], r =>
        {
            Assert.Equal(HttpStatusCode.Unauthorized, r.Status);
            Assert.Equal("auth.unauthenticated", r.Code);
        });
    }

    [Fact]
    public async Task Login_without_a_csrf_token_or_with_a_forged_one_is_rejected_before_any_password_check()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await ProvisionAsync(factory);
        using var browser = Browser(factory);
        var body = new { username = AdminUser, password = AdminPassword };

        var missing = await browser.SendAsync(HttpMethod.Post, "/api/admin/auth/login", body);
        await browser.RefreshCsrfAsync();
        browser.CsrfToken = browser.CsrfToken![..^4] + "AAAA";
        var forged = await browser.SendAsync(HttpMethod.Post, "/api/admin/auth/login", body);

        Assert.All([missing, forged], r =>
        {
            Assert.Equal(HttpStatusCode.Forbidden, r.Status);
            Assert.Equal("auth.csrf_token_invalid", r.Code);
            AssertNoStore(r.Raw);
        });
        Assert.Equal(0, await CountAsync("identity_access.staff_sessions"));
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM identity_access.security_audit_events WHERE event_type LIKE 'login%'"));
    }

    [Fact]
    public async Task A_token_without_its_cookie_or_from_another_browser_is_rejected()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await ProvisionAsync(factory);
        using var victim = await SignedInAsync(factory);
        using var attacker = Browser(factory);
        var attackerToken = await attacker.RefreshCsrfAsync();

        // Victim's cookies, attacker's token (token not bound to victim's antiforgery cookie + identity).
        victim.CsrfToken = attackerToken;
        var crossToken = await victim.LogoutAsync();

        // Token but no antiforgery cookie.
        using var cookieless = Browser(factory);
        await cookieless.RefreshCsrfAsync();
        cookieless.Cookies.Remove("__Host-DentalClinic.Csrf");
        var noCookie = await cookieless.SendAsync(HttpMethod.Post, "/api/admin/auth/login", new { username = AdminUser, password = AdminPassword });

        Assert.All([crossToken, noCookie], r =>
        {
            Assert.Equal(HttpStatusCode.Forbidden, r.Status);
            Assert.Equal("auth.csrf_token_invalid", r.Code);
        });
        Assert.Equal(HttpStatusCode.OK, (await victim.GetAsync("/api/admin/auth/me")).Status); // logout did NOT happen
        Assert.Equal(0, await ScalarAsync("SELECT count(*) FROM identity_access.staff_sessions WHERE revoked_at_utc IS NOT NULL"));
    }

    [Fact]
    public async Task The_anonymous_pre_login_token_cannot_be_reused_after_login()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await ProvisionAsync(factory);
        using var browser = Browser(factory);
        var anonymousToken = await browser.RefreshCsrfAsync();
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Post, "/api/admin/auth/login", new { username = AdminUser, password = AdminPassword })).Status);

        browser.CsrfToken = anonymousToken; // token bound to the anonymous identity
        var stale = await browser.LogoutAsync();
        await browser.RefreshCsrfAsync();
        var fresh = await browser.LogoutAsync();

        Assert.Equal(HttpStatusCode.Forbidden, stale.Status);
        Assert.Equal("auth.csrf_token_invalid", stale.Code);
        Assert.Equal(HttpStatusCode.NoContent, fresh.Status);
    }

    [Theory]
    [InlineData("https://evil.example", "same-origin")]
    [InlineData("http://localhost", "same-origin")]
    [InlineData("null", "same-origin")]
    [InlineData(AdminBrowser.Origin, "cross-site")]
    [InlineData(AdminBrowser.Origin, "same-site")]
    [InlineData(null, "cross-site")]
    public async Task Cross_origin_writes_are_rejected_even_with_a_valid_token(string? origin, string fetchSite)
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await ProvisionAsync(factory);
        using var browser = await SignedInAsync(factory);

        var logout = await browser.SendAsync(HttpMethod.Post, "/api/admin/auth/logout", origin: origin, fetchSite: fetchSite);
        using var fresh = Browser(factory);
        await fresh.RefreshCsrfAsync();
        var login = await fresh.SendAsync(HttpMethod.Post, "/api/admin/auth/login", new { username = AdminUser, password = AdminPassword }, origin: origin, fetchSite: fetchSite);

        Assert.All([logout, login], r =>
        {
            Assert.Equal(HttpStatusCode.Forbidden, r.Status);
            Assert.Equal("auth.csrf_origin_rejected", r.Code);
        });
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/admin/auth/me")).Status);
        Assert.Equal(1, await CountAsync("identity_access.staff_sessions"));
    }

    [Theory]
    [InlineData("GET", "/api/admin/auth/csrf")]
    [InlineData("POST", "/api/admin/auth/login")]
    [InlineData("GET", "/api/admin/appointments")]
    public async Task Plain_http_admin_requests_fail_closed_with_https_required(string method, string path)
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://localhost") });

        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path), Ct);
        var body = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("auth.https_required", body.RootElement.GetProperty("code").GetString());
        Assert.False(response.Headers.Contains("Set-Cookie"));
        AssertNoStore(response);
    }

    [Fact]
    public async Task Admin_responses_never_grant_credentialed_cross_origin_access()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = DevFactory();
        await ProvisionAsync(factory);
        using var browser = await SignedInAsync(factory);

        var preflight = await browser.SendAsync(HttpMethod.Options, "/api/admin/appointments", origin: null, fetchSite: "cross-site", customize: r =>
        {
            r.Headers.Add("Origin", "https://evil.example");
            r.Headers.Add("Access-Control-Request-Method", "GET");
            r.Headers.Add("Access-Control-Request-Headers", "X-CSRF-TOKEN");
        });
        var read = await browser.SendAsync(HttpMethod.Get, "/api/admin/auth/me", fetchSite: "cross-site", customize: r => r.Headers.Add("Origin", "https://evil.example"));

        foreach (var response in new[] { preflight, read })
        {
            Assert.False(response.Raw.Headers.Contains("Access-Control-Allow-Origin"));
            Assert.False(response.Raw.Headers.Contains("Access-Control-Allow-Credentials"));
        }

        Assert.Null(factory.Services.GetService<Microsoft.AspNetCore.Cors.Infrastructure.ICorsService>()); // no CORS at all
    }

    [Fact]
    public async Task Public_catalog_and_availability_stay_anonymous_and_unaffected_by_admin_auth()
    {
        await ArrangeEmptyDatabaseAsync();
        await SeedBookableAsync();
        await using var factory = DevFactory();
        using var client = factory.CreateClient();

        using var services = await client.GetAsync("/api/services", Ct);
        using var doctors = await client.GetAsync("/api/doctors", Ct);
        using var capabilities = await client.GetAsync("/api/booking/capabilities", Ct);

        Assert.Equal(HttpStatusCode.OK, services.StatusCode);
        Assert.Equal(HttpStatusCode.OK, doctors.StatusCode);
        Assert.Equal(HttpStatusCode.OK, capabilities.StatusCode);
        Assert.False(services.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Production_host_sends_hsts_and_the_same_cookie_flags()
    {
        await ArrangeEmptyDatabaseAsync();
        await using var factory = new ApiFactory("Production", Database.ConnectionString);
        await ProvisionAsync(factory);
        using var browser = Browser(factory);

        var login = await browser.LoginAsync(AdminUser, AdminPassword);

        Assert.Equal(HttpStatusCode.OK, login.Status);

        // HSTS is (by ASP.NET Core design) not sent to localhost, so ask as the real host name would.
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://clinic.example/api/services");
        using var hsts = await browser.Client.SendAsync(request, Ct);
        Assert.True(hsts.Headers.Contains("Strict-Transport-Security"));
        var cookie = browser.SetCookieHeaders.First(h => h.StartsWith("__Host-DentalClinic.Admin=", StringComparison.Ordinal)).ToLowerInvariant();
        Assert.Contains("; secure", cookie, StringComparison.Ordinal);
        Assert.Contains("; httponly", cookie, StringComparison.Ordinal);
        Assert.Contains("; samesite=strict", cookie, StringComparison.Ordinal);
    }
}
