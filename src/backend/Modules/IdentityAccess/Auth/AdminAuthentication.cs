using DentalClinic.Modules.IdentityAccess.Domain;
using DentalClinic.Modules.IdentityAccess.Persistence;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DentalClinic.Modules.IdentityAccess.Auth;

/// <summary>Public constants of the admin authentication design (DEC-018).</summary>
public static class AdminAuthentication
{
    public const string Scheme = "DentalClinicAdmin";

    /// <summary>Authorization policy required by every private <c>/api/admin</c> endpoint (host applies it to the group).</summary>
    public const string PolicyName = "clinic_admin";

    /// <summary>
    /// <c>__Host-</c> prefix: the browser accepts it only with <c>Secure</c>, <c>Path=/</c> and no <c>Domain</c>, so it is
    /// bound to this exact origin. Same-origin deployment (DEC-010): the Angular app and the API share one origin.
    /// </summary>
    public const string CookieName = "__Host-DentalClinic.Admin";

    public const string AntiforgeryCookieName = "__Host-DentalClinic.Csrf";
    public const string AntiforgeryHeaderName = "X-CSRF-TOKEN";
    public const string AdminPathPrefix = "/api/admin";

    internal static ProblemHttpResult Problem(int status, string code, string title, string detail) =>
        TypedResults.Problem(detail: detail, statusCode: status, title: title,
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });

    internal static Task WriteProblemAsync(HttpContext http, int status, string code, string title, string detail)
    {
        http.Response.Headers.CacheControl = "no-store";
        return Problem(status, code, title, detail).ExecuteAsync(http);
    }

    /// <summary>Cookie authentication: HttpOnly, Secure, SameSite=Strict, session cookie; API-style 401/403 problems.</summary>
    internal static void ConfigureCookie(CookieAuthenticationOptions cookie, AdminAuthOptions settings)
    {
        cookie.Cookie.Name = CookieName;
        cookie.Cookie.HttpOnly = true;
        cookie.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        cookie.Cookie.SameSite = SameSiteMode.Strict;
        cookie.Cookie.Path = "/";
        cookie.Cookie.IsEssential = true;
        cookie.ExpireTimeSpan = TimeSpan.FromHours(settings.AbsoluteLifetimeHours); // server-side expiry is authoritative
        cookie.SlidingExpiration = false;
        cookie.Events = new CookieAuthenticationEvents
        {
            OnValidatePrincipal = context => context.HttpContext.RequestServices.GetRequiredService<AdminSessionValidator>().ValidateAsync(context),
            OnRedirectToLogin = context => WriteProblemAsync(context.HttpContext, StatusCodes.Status401Unauthorized,
                "auth.unauthenticated", "Sign-in required.", "Sign in to the admin portal to continue."),
            OnRedirectToAccessDenied = context => WriteProblemAsync(context.HttpContext, StatusCodes.Status403Forbidden,
                "auth.forbidden", "Access denied.", "Your account does not have access to this resource."),
            OnRedirectToLogout = _ => Task.CompletedTask,
            OnRedirectToReturnUrl = _ => Task.CompletedTask,
        };
    }

    internal static void ConfigureAntiforgery(AntiforgeryOptions antiforgery)
    {
        antiforgery.HeaderName = AntiforgeryHeaderName;
        antiforgery.Cookie.Name = AntiforgeryCookieName;
        antiforgery.Cookie.HttpOnly = true;
        antiforgery.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        antiforgery.Cookie.SameSite = SameSiteMode.Strict;
        antiforgery.Cookie.Path = "/";
    }

    /// <summary>
    /// Host middleware for <c>/api/admin</c>, run after authentication:
    /// <list type="bullet">
    /// <item>every response is <c>Cache-Control: no-store</c> (private data must never be cached);</item>
    /// <item>plain-HTTP requests are refused (<c>400 auth.https_required</c>): the cookies are Secure-only;</item>
    /// <item>every state-changing request (anything but GET/HEAD/OPTIONS), including login and logout, must come from
    ///   this origin (<c>Origin</c> / <c>Sec-Fetch-Site</c>) AND carry a valid antiforgery token in
    ///   <see cref="AntiforgeryHeaderName"/>. SameSite cookies are defence in depth, not the CSRF control.
    ///   This applies automatically to future admin mutations.</item>
    /// </list>
    /// </summary>
    public static IApplicationBuilder UseAdminRequestProtection(this IApplicationBuilder app) =>
        app.Use(async (http, next) =>
        {
            if (!http.Request.Path.StartsWithSegments(AdminPathPrefix, StringComparison.OrdinalIgnoreCase))
            {
                await next(http);
                return;
            }

            http.Response.OnStarting(() =>
            {
                http.Response.Headers.CacheControl = "no-store";
                http.Response.Headers.Pragma = "no-cache";
                return Task.CompletedTask;
            });

            // Secure-only cookies cannot work over plain HTTP: fail closed with a clear answer. Behind a TLS-terminating
            // proxy, configure forwarded headers so the request is seen as HTTPS (IdentityAccess README).
            if (!http.Request.IsHttps)
            {
                await WriteProblemAsync(http, StatusCodes.Status400BadRequest, "auth.https_required",
                    "HTTPS required.", "The admin portal is only available over HTTPS.");
                return;
            }

            if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method) && !HttpMethods.IsOptions(http.Request.Method))
            {
                if (!IsSameOrigin(http))
                {
                    await WriteProblemAsync(http, StatusCodes.Status403Forbidden, "auth.csrf_origin_rejected",
                        "Request rejected.", "Cross-site requests are not allowed for the admin portal.");
                    return;
                }

                try
                {
                    await http.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(http);
                }
                catch (AntiforgeryValidationException)
                {
                    await WriteProblemAsync(http, StatusCodes.Status403Forbidden, "auth.csrf_token_invalid",
                        "Request rejected.", "The anti-forgery token is missing or invalid. Reload the page and try again.");
                    return;
                }
            }

            await next(http);
        });

    /// <summary>
    /// Origin must equal this request's scheme://host when present; <c>Sec-Fetch-Site</c> must not be cross-site.
    /// Behind a TLS-terminating proxy, forwarded headers must be configured so scheme and host are correct.
    /// </summary>
    internal static bool IsSameOrigin(HttpContext http)
    {
        var fetchSite = http.Request.Headers["Sec-Fetch-Site"].ToString();
        if (fetchSite.Length > 0 && fetchSite is not ("same-origin" or "none"))
        {
            return false;
        }

        var origin = http.Request.Headers.Origin.ToString();
        if (origin.Length == 0)
        {
            return true; // non-browser clients; the antiforgery token is still required
        }

        return string.Equals(origin, $"{http.Request.Scheme}://{http.Request.Host}", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Runs on every authenticated admin request (cookie <c>OnValidatePrincipal</c>). The session must exist, not be
/// revoked or expired (idle and absolute), its account must be active with the same security stamp and role.
/// Otherwise the principal is rejected and the cookie removed. Idle expiry slides, throttled to one write per minute.
/// </summary>
internal sealed partial class AdminSessionValidator(
    IdentityAccessDbContext db, IOptions<AdminAuthOptions> options, TimeProvider clock, ILogger<AdminSessionValidator> logger)
{
    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(1);

    public async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var principal = context.Principal;
        var hash = principal is null ? null : AdminSignInService.TokenHash(principal);
        var now = clock.GetUtcNow().UtcDateTime;
        var found = hash is null
            ? null
            : await db.StaffSessions
                .Where(s => s.TokenHash == hash)
                .Join(db.StaffAccounts, s => s.StaffAccountId, a => a.Id, (s, a) => new { Session = s, Account = a })
                .SingleOrDefaultAsync(context.HttpContext.RequestAborted);

        var stamp = principal?.FindFirst(AdminClaims.SecurityStamp)?.Value;
        var valid = found is not null
                    && found.Session.IsUsable(now)
                    && found.Account.IsActive
                    && found.Account.Role == StaffRoles.ClinicAdmin
                    && string.Equals(found.Account.SecurityStamp, found.Session.SecurityStamp, StringComparison.Ordinal)
                    && string.Equals(stamp, found.Account.SecurityStamp, StringComparison.Ordinal);

        if (!valid)
        {
            // Only an ACTIVE session is revoked and audited, exactly once. Replays of an already revoked cookie (after
            // logout, expiry, disable, …) are rejected without any database write.
            if (found is not null && found.Session.RevokedAtUtc is null)
            {
                await RevokeOnceAsync(found.Session.Id, found.Account.Id, now, context.HttpContext.RequestAborted);
            }

            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(AdminAuthentication.Scheme);
            return;
        }

        if (now - found!.Session.LastSeenAtUtc >= TouchInterval)
        {
            found.Session.Touch(now, TimeSpan.FromMinutes(options.Value.IdleTimeoutMinutes));
            await db.SaveChangesAsync(context.HttpContext.RequestAborted);
        }

        context.HttpContext.Items[typeof(StaffSession)] = found.Session;
    }

    /// <summary>
    /// Active → revoked transition as ONE conditional UPDATE (<c>WHERE revoked_at_utc IS NULL</c>) plus its audit row, in
    /// one transaction. Concurrent requests with the same invalid cookie race on the row lock; PostgreSQL re-checks the
    /// condition for the waiter, so exactly one of them updates a row and writes the <c>session_rejected</c> event.
    /// </summary>
    private async Task RevokeOnceAsync(Guid sessionId, Guid accountId, DateTime now, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var revoked = await db.StaffSessions
            .Where(s => s.Id == sessionId && s.RevokedAtUtc == null)
            .ExecuteUpdateAsync(
                set => set.SetProperty(s => s.RevokedAtUtc, now).SetProperty(s => s.RevokedReason, "invalid_or_expired"),
                cancellationToken);
        if (revoked == 1)
        {
            db.SecurityAuditEvents.Add(new SecurityAuditEvent(AuditEvents.SessionRejected, accountId, sessionId, now));
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        if (revoked == 1)
        {
            LogRejected(logger, sessionId);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Admin session {SessionId} rejected (revoked, expired, disabled or stale).")]
    private static partial void LogRejected(ILogger logger, Guid sessionId);
}
