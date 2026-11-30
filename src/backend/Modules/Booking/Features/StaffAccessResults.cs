using DentalClinic.Modules.IdentityAccess.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace DentalClinic.Modules.Booking.Features;

/// <summary>
/// Booking's use of the IdentityAccess contracts on admin endpoints (EDHR-002A). The route-level permission is
/// enforced by the host's group policy BEFORE a handler runs; these helpers cover the finer, action- or
/// resource-specific rules inside handlers and their audit rows. A required audit that cannot be written throws
/// <see cref="AccessAuditUnavailableException"/>, which the admin group turns into <c>503 audit.unavailable</c>.
/// </summary>
internal static class StaffAccessResults
{
    /// <summary>The access snapshot the session validator loaded for this request (always present behind the group policy).</summary>
    public static StaffAccessSnapshot Current(HttpContext http) =>
        StaffAccessSnapshot.From(http.Items) ?? throw new InvalidOperationException("No staff access snapshot: the admin group policy did not run.");

    public static string? Route(HttpContext http) =>
        AccessAuditRoute.Of(http.Request.Method, (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText);

    public static AccessAuditEntry Entry(
        HttpContext http, StaffAccessSnapshot access, string permission, string action, string? resourceType, Guid? resourceId, string outcome, string? detail = null) =>
        new(access.StaffAccountId, access.SessionId, permission, action, resourceType, resourceId, outcome, Route(http), detail);

    /// <summary>
    /// Records a committed <c>denied</c> row, then answers <c>403 auth.forbidden</c>. Called BEFORE any lookup of the
    /// target, so the answer never depends on whether the object exists.
    /// </summary>
    public static async Task<ProblemHttpResult> ForbiddenAsync(
        HttpContext http, IAccessAudit audit, StaffAccessSnapshot access, string permission, string action, string? resourceType, string? detail,
        CancellationToken cancellationToken)
    {
        await audit.RecordCommittedAsync(Entry(http, access, permission, action, resourceType, null, AccessAuditOutcomes.Denied, detail), cancellationToken);
        return Forbidden();
    }

    /// <summary>Records a committed <c>denied</c> row for an out-of-scope or unknown target (the caller answers not-found).</summary>
    public static Task DeniedOutOfScopeAsync(
        HttpContext http, IAccessAudit audit, StaffAccessSnapshot access, string permission, string action, string resourceType, Guid? resourceId,
        CancellationToken cancellationToken) =>
        audit.RecordCommittedAsync(Entry(http, access, permission, action, resourceType, resourceId, AccessAuditOutcomes.Denied), cancellationToken);

    public static ProblemHttpResult Forbidden() =>
        TypedResults.Problem(detail: "Your account does not have access to this resource.", statusCode: StatusCodes.Status403Forbidden,
            title: "Access denied.", extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "auth.forbidden" });
}
