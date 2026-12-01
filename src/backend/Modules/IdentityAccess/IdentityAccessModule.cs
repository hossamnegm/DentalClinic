using System.Threading.RateLimiting;
using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.IdentityAccess.Access;
using DentalClinic.Modules.IdentityAccess.Auth;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.IdentityAccess.Domain;
using DentalClinic.Modules.IdentityAccess.Persistence;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace DentalClinic.Modules.IdentityAccess;

/// <summary>
/// Composition entry point for the Identity &amp; Access module: staff accounts, cookie sessions, antiforgery and the
/// security audit trail (MVP-005, proposed DEC-018). No registration endpoint, no default account: accounts come only
/// from the owner-run <see cref="Cli.AdminCli"/>.
/// </summary>
public static class IdentityAccessModule
{
    public const string LoginRateLimitPolicy = "admin-login";

    public static IServiceCollection AddIdentityAccessModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddModuleDbContext<IdentityAccessDbContext>(IdentityAccessDbContext.Schema);
        services.TryAddSingleton(TimeProvider.System);

        services.AddOptions<AdminAuthOptions>()
            .Bind(configuration.GetSection(AdminAuthOptions.SectionName))
            .Validate(o => !o.Validate().Any(), "IdentityAccess:AdminAuth settings are out of bounds.")
            .ValidateOnStart();

        services.AddOptions<PasswordHasherOptions>()
            .Configure<IOptions<AdminAuthOptions>>((hasher, auth) =>
            {
                hasher.CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV3;
                hasher.IterationCount = auth.Value.PasswordHashIterations;
            });
        services.AddScoped<IPasswordHasher<StaffAccount>, PasswordHasher<StaffAccount>>();
        services.AddScoped<AdminSignInService>();
        services.AddScoped<AdminSessionValidator>();

        services.AddAuthentication(AdminAuthentication.Scheme).AddCookie(AdminAuthentication.Scheme);
        services.AddOptions<CookieAuthenticationOptions>(AdminAuthentication.Scheme)
            .Configure<IOptions<AdminAuthOptions>>((cookie, auth) => AdminAuthentication.ConfigureCookie(cookie, auth.Value));

        // EDHR-002A: one group policy; the endpoint's declared StaffEndpointAccess decides (default-deny, no role claim).
        services.AddAuthorization(authorization => authorization.AddPolicy(AdminAuthentication.PolicyName, policy => policy
            .AddAuthenticationSchemes(AdminAuthentication.Scheme)
            .RequireAuthenticatedUser()
            .AddRequirements(new StaffEndpointAccessRequirement())));
        services.AddSingleton<IAuthorizationHandler, StaffEndpointAccessHandler>();
        services.AddScoped<IStaffAccessGuard, StaffAccessGuard>();
        services.AddSingleton<ISessionReadObserver, NoOpSessionReadObserver>();
        services.AddScoped<IAccessAudit, AccessAuditWriter>();

        services.AddAntiforgery(AdminAuthentication.ConfigureAntiforgery);

        services.AddRateLimiter(limiter => limiter.AddPolicy(LoginRateLimitPolicy, http =>
        {
            var perMinute = http.RequestServices.GetRequiredService<IOptions<AdminAuthOptions>>().Value.LoginRequestsPerMinutePerClient;
            return RateLimitPartition.GetFixedWindowLimiter(
                $"admin-login:{http.Connection.RemoteIpAddress?.ToString() ?? "unknown"}",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
        }));

        return services;
    }

    public static IEndpointRouteBuilder MapIdentityAccessEndpoints(this IEndpointRouteBuilder api)
    {
        // No public endpoints: admin endpoints are mapped on the protected admin group (MapIdentityAccessAdminEndpoints).
        return api;
    }

    /// <summary>Maps <c>/auth/*</c> and the access audit viewer onto the host's protected <c>/api/admin</c> group.</summary>
    public static IEndpointRouteBuilder MapIdentityAccessAdminEndpoints(this IEndpointRouteBuilder admin)
    {
        AdminAuthEndpoints.Map(admin);
        AccessAuditEndpoints.Map(admin); // EDHR-002A: GET /api/admin/audit/access (audit.read)
        return admin;
    }

    /// <summary>
    /// Host wiring of the private staff API group (EDHR-002A): the group policy (authenticated staff session + the
    /// endpoint's declared access) and the fail-closed audit filter. Call once on the <c>/api/admin</c> group.
    /// </summary>
    public static RouteGroupBuilder RequireStaffEndpointAccess(this RouteGroupBuilder admin)
    {
        ArgumentNullException.ThrowIfNull(admin);
        admin.RequireAuthorization(AdminAuthentication.PolicyName);
        admin.AddEndpointFilter<AccessAuditFailureFilter>();
        return admin;
    }
}
