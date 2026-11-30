using System.Security.Claims;
using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.IdentityAccess.Domain;
using DentalClinic.Modules.IdentityAccess.Persistence;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.IdentityAccess.Auth;

public sealed record AdminLoginRequest(string? Username, string? Password);

/// <summary>
/// The signed-in staff member as the server sees it NOW. EDHR-002A adds (additively) <paramref name="Permissions"/>,
/// <paramref name="LinkedDoctorId"/> and <paramref name="CalendarBlockScope"/>; <paramref name="Roles"/> now lists the
/// account's active roles. The UI uses these only to hide what the server would refuse anyway.
/// </summary>
/// <param name="CalendarBlockScope"><c>all</c> (clinic_admin), <c>own</c> (doctor with an active link to an active
/// doctor: <paramref name="LinkedDoctorId"/>) or <c>none</c>.</param>
public sealed record AdminSessionResponse(
    string Username,
    string DisplayName,
    IReadOnlyList<string> Roles,
    DateTime SessionExpiresAtUtc,
    IReadOnlyList<string> Permissions,
    Guid? LinkedDoctorId,
    string CalendarBlockScope);

public sealed record CsrfTokenResponse(string Token);

/// <summary>
/// <c>/api/admin/auth/*</c>, mapped on the host's admin group. Explicit access declarations (EDHR-002A): <c>csrf</c> and
/// <c>login</c> are the only anonymous exceptions (still HTTPS + same-origin + antiforgery, login rate limited);
/// <c>me</c> and <c>logout</c> need a valid staff session and no business permission. All POSTs pass the host's origin +
/// antiforgery check.
/// </summary>
internal static class AdminAuthEndpoints
{
    private const long MaxBodyBytes = 1024;

    public static void Map(IEndpointRouteBuilder admin)
    {
        var auth = admin.MapGroup("/auth").WithTags("Admin authentication");

        // Anonymous: issues the antiforgery cookie + request token for the CURRENT identity (call again after login).
        auth.MapGet("/csrf", (HttpContext http, IAntiforgery antiforgery) =>
                TypedResults.Ok(new CsrfTokenResponse(antiforgery.GetAndStoreTokens(http).RequestToken!)))
            .AllowAnonymous()
            .WithMetadata(StaffEndpointAccess.Anonymous());

        auth.MapPost("/login", LoginAsync)
            .AllowAnonymous()
            .WithMetadata(StaffEndpointAccess.Anonymous())
            .RequireRateLimiting(IdentityAccessModule.LoginRateLimitPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        auth.MapPost("/logout", LogoutAsync).WithMetadata(StaffEndpointAccess.Session());
        auth.MapGet("/me", MeAsync).WithMetadata(StaffEndpointAccess.Session());
    }

    internal static async Task<Results<Ok<AdminSessionResponse>, ProblemHttpResult>> LoginAsync(
        AdminLoginRequest? request, HttpContext http, AdminSignInService signIn, IClinicDoctorStatusReader doctors, CancellationToken cancellationToken)
    {
        if (request?.Username is not { Length: > 0 and <= 128 } username || request.Password is not { Length: > 0 and <= PasswordPolicy.MaxLength } password)
        {
            return AdminAuthentication.Problem(StatusCodes.Status400BadRequest, "auth.invalid_request",
                "Invalid sign-in request.", "Username and password are required.");
        }

        if (await signIn.SignInAsync(username, password, cancellationToken) is not SignInResult.Succeeded succeeded)
        {
            // One answer for unknown user, wrong password, locked, disabled and role-less accounts (no enumeration).
            return AdminAuthentication.Problem(StatusCodes.Status401Unauthorized, "auth.invalid_credentials",
                "Sign-in failed.", "The username or password is incorrect, or sign-in is temporarily unavailable for this account.");
        }

        // Replace any previous session cookie; the cookie is a browser-session cookie (not persistent).
        await http.SignInAsync(AdminAuthentication.Scheme, succeeded.Principal, new AuthenticationProperties { IsPersistent = false });
        return TypedResults.Ok(await ResponseAsync(succeeded.Account, succeeded.SessionExpiresAtUtc, succeeded.Access, doctors, cancellationToken));
    }

    internal static async Task<NoContent> LogoutAsync(HttpContext http, AdminSignInService signIn, CancellationToken cancellationToken)
    {
        await signIn.RevokeAsync(http.User, "logout", cancellationToken);
        await http.SignOutAsync(AdminAuthentication.Scheme);
        return TypedResults.NoContent();
    }

    internal static async Task<Results<Ok<AdminSessionResponse>, ProblemHttpResult>> MeAsync(
        ClaimsPrincipal user, HttpContext http, IdentityAccessDbContext db, IClinicDoctorStatusReader doctors, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var accountId)
            || http.Items[typeof(StaffSession)] is not StaffSession session
            || StaffAccessSnapshot.From(http.Items) is not { } access)
        {
            return AdminAuthentication.Problem(StatusCodes.Status401Unauthorized, "auth.unauthenticated",
                "Sign-in required.", "Sign in to the admin portal to continue.");
        }

        var account = await db.StaffAccounts.AsNoTracking().SingleAsync(a => a.Id == accountId, cancellationToken);
        return TypedResults.Ok(await ResponseAsync(account, session.AbsoluteExpiresAtUtc, access, doctors, cancellationToken));
    }

    private static async Task<AdminSessionResponse> ResponseAsync(
        StaffAccount account, DateTime expiresAtUtc, StaffAccessSnapshot access, IClinicDoctorStatusReader doctors, CancellationToken cancellationToken)
    {
        var scope = "none";
        if (access.HasGlobalCalendarBlockScope)
        {
            scope = "all";
        }
        else if (access.OwnCalendarBlockDoctorId is { } own && await doctors.GetDoctorStatusAsync(own, cancellationToken) == ClinicDoctorStatus.Active)
        {
            scope = "own";
        }

        return new AdminSessionResponse(account.Username, account.DisplayName, access.Roles, expiresAtUtc, access.Permissions, access.LinkedDoctorId, scope);
    }
}
