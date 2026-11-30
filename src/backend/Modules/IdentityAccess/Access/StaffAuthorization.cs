using DentalClinic.Modules.IdentityAccess.Auth;
using DentalClinic.Modules.IdentityAccess.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace DentalClinic.Modules.IdentityAccess.Access;

/// <summary>The one requirement of the host's <c>/api/admin</c> group policy: the endpoint's declared access holds.</summary>
internal sealed class StaffEndpointAccessRequirement : IAuthorizationRequirement;

/// <summary>
/// Default-deny evaluation of <see cref="StaffEndpointAccess"/> (EDHR-002A): exactly one declaration must exist on the
/// endpoint; <c>AuthenticatedSession</c> needs the session validator's snapshot (≥ 1 active role); <c>Permission</c> needs
/// the permission in the CURRENT database roles (never cookie claims). Anything else (no or several declarations, no
/// snapshot) is not authorized. There is no implicit clinic_admin fallback.
/// </summary>
internal sealed class StaffEndpointAccessHandler : AuthorizationHandler<StaffEndpointAccessRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, StaffEndpointAccessRequirement requirement)
    {
        if (context.Resource is HttpContext http
            && StaffAccessSnapshot.From(http.Items) is { } snapshot
            && Declaration(http.GetEndpoint()) is { } access
            && access.Kind switch
            {
                StaffEndpointAccessKind.AuthenticatedSession => true,
                StaffEndpointAccessKind.Permission => access.Permission is { } permission && snapshot.Has(permission),
                _ => false,
            })
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }

    internal static StaffEndpointAccess? Declaration(Endpoint? endpoint) =>
        endpoint?.Metadata.GetOrderedMetadata<StaffEndpointAccess>() is [var single] ? single : null;
}

/// <summary>Writes the stable denial answers and their audit rows.</summary>
internal static class StaffAccessDenial
{
    /// <summary>
    /// Authenticated caller refused by the endpoint's declared access (403, cookie <c>OnRedirectToAccessDenied</c>): one
    /// committed <c>denied</c> audit row, then <c>403 auth.forbidden</c>. Nothing about the target is looked up or
    /// disclosed. When the audit cannot be written: <c>503 audit.unavailable</c>.
    /// </summary>
    public static async Task WriteForbiddenAsync(HttpContext http)
    {
        var snapshot = StaffAccessSnapshot.From(http.Items);
        if (snapshot is not null)
        {
            var endpoint = http.GetEndpoint();
            var entry = new AccessAuditEntry(
                snapshot.StaffAccountId, snapshot.SessionId, StaffEndpointAccessHandler.Declaration(endpoint)?.Permission,
                AccessAuditActions.Request, null, null, AccessAuditOutcomes.Denied, RouteOf(http.Request.Method, endpoint));
            try
            {
                await http.RequestServices.GetRequiredService<IAccessAudit>().RecordCommittedAsync(entry, http.RequestAborted);
            }
            catch (AccessAuditUnavailableException)
            {
                await WriteAuditUnavailableAsync(http);
                return;
            }
        }

        await AdminAuthentication.WriteProblemAsync(http, StatusCodes.Status403Forbidden,
            "auth.forbidden", "Access denied.", "Your account does not have access to this resource.");
    }

    public static Task WriteAuditUnavailableAsync(HttpContext http) =>
        AdminAuthentication.WriteProblemAsync(http, StatusCodes.Status503ServiceUnavailable, AccessAuditUnavailableException.ProblemCode,
            "Audit unavailable.", "The request could not be recorded in the access audit, so it was not processed. Please try again.");

    /// <summary>Method + route TEMPLATE (never the concrete path, ids or query), within the audit column's format.</summary>
    internal static string? RouteOf(string method, Endpoint? endpoint) =>
        AccessAuditRoute.Of(method, (endpoint as RouteEndpoint)?.RoutePattern.RawText);
}

/// <summary>Startup and test check: every <c>/api/admin</c> endpoint declares exactly one consistent access rule.</summary>
public static class StaffEndpointAccessValidation
{
    /// <summary>
    /// Problems for every admin endpoint without exactly one <see cref="StaffEndpointAccess"/>, with an anonymous
    /// declaration not matching <c>AllowAnonymous</c> (or vice versa), or with an unknown permission. Empty when valid.
    /// </summary>
    public static IReadOnlyList<string> Problems(IEnumerable<Endpoint> endpoints)
    {
        var problems = new List<string>();
        foreach (var endpoint in endpoints.OfType<RouteEndpoint>())
        {
            var route = endpoint.RoutePattern.RawText ?? string.Empty;
            if (!route.StartsWith(AdminAuthentication.AdminPathPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var methods = string.Join(",", endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"]);
            var declared = endpoint.Metadata.GetOrderedMetadata<StaffEndpointAccess>();
            var anonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;
            if (declared.Count != 1)
            {
                problems.Add($"{methods} {route}: {declared.Count} access declarations (exactly one is required).");
                continue;
            }

            var access = declared[0];
            if ((access.Kind == StaffEndpointAccessKind.Anonymous) != anonymous)
            {
                problems.Add($"{methods} {route}: anonymous declaration and AllowAnonymous disagree.");
            }

            if (access.Kind == StaffEndpointAccessKind.Permission && (access.Permission is null || !StaffPermissions.All.Contains(access.Permission)))
            {
                problems.Add($"{methods} {route}: unknown permission '{access.Permission}'.");
            }
        }

        return problems;
    }

    /// <summary>Throws (the host refuses to start) when <see cref="Problems"/> reports anything.</summary>
    public static void EnsureValid(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        var problems = Problems(routes.DataSources.SelectMany(d => d.Endpoints));
        if (problems.Count > 0)
        {
            throw new InvalidOperationException("Admin endpoint access is not declared correctly (EDHR-002A default-deny):\n" + string.Join("\n", problems));
        }
    }
}
