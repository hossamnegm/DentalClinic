using System.Security.Claims;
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

public sealed record AdminSessionResponse(string Username, string DisplayName, IReadOnlyList<string> Roles, DateTime SessionExpiresAtUtc);

public sealed record CsrfTokenResponse(string Token);

/// <summary>
/// <c>/api/admin/auth/*</c>. Mapped on the host's admin group, which requires <see cref="AdminAuthentication.PolicyName"/>
/// by default; only <c>csrf</c> and <c>login</c> opt out. All POSTs pass the host's origin + antiforgery check.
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
            .AllowAnonymous();

        auth.MapPost("/login", LoginAsync)
            .AllowAnonymous()
            .RequireRateLimiting(IdentityAccessModule.LoginRateLimitPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        auth.MapPost("/logout", LogoutAsync);
        auth.MapGet("/me", MeAsync);
    }

    internal static async Task<Results<Ok<AdminSessionResponse>, ProblemHttpResult>> LoginAsync(
        AdminLoginRequest? request, HttpContext http, AdminSignInService signIn, CancellationToken cancellationToken)
    {
        if (request?.Username is not { Length: > 0 and <= 128 } username || request.Password is not { Length: > 0 and <= PasswordPolicy.MaxLength } password)
        {
            return AdminAuthentication.Problem(StatusCodes.Status400BadRequest, "auth.invalid_request",
                "Invalid sign-in request.", "Username and password are required.");
        }

        if (await signIn.SignInAsync(username, password, cancellationToken) is not SignInResult.Succeeded succeeded)
        {
            // One answer for unknown user, wrong password, locked and disabled accounts (no enumeration).
            return AdminAuthentication.Problem(StatusCodes.Status401Unauthorized, "auth.invalid_credentials",
                "Sign-in failed.", "The username or password is incorrect, or sign-in is temporarily unavailable for this account.");
        }

        // Replace any previous session cookie; the cookie is a browser-session cookie (not persistent).
        await http.SignInAsync(AdminAuthentication.Scheme, succeeded.Principal, new AuthenticationProperties { IsPersistent = false });
        return TypedResults.Ok(new AdminSessionResponse(
            succeeded.Account.Username, succeeded.Account.DisplayName, [succeeded.Account.Role], succeeded.SessionExpiresAtUtc));
    }

    internal static async Task<NoContent> LogoutAsync(HttpContext http, AdminSignInService signIn, CancellationToken cancellationToken)
    {
        await signIn.RevokeAsync(http.User, "logout", cancellationToken);
        await http.SignOutAsync(AdminAuthentication.Scheme);
        return TypedResults.NoContent();
    }

    internal static async Task<Results<Ok<AdminSessionResponse>, ProblemHttpResult>> MeAsync(
        ClaimsPrincipal user, HttpContext http, IdentityAccessDbContext db, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var accountId)
            || http.Items[typeof(StaffSession)] is not StaffSession session)
        {
            return AdminAuthentication.Problem(StatusCodes.Status401Unauthorized, "auth.unauthenticated",
                "Sign-in required.", "Sign in to the admin portal to continue.");
        }

        var account = await db.StaffAccounts.AsNoTracking().SingleAsync(a => a.Id == accountId, cancellationToken);
        return TypedResults.Ok(new AdminSessionResponse(account.Username, account.DisplayName, [account.Role], session.AbsoluteExpiresAtUtc));
    }
}
