using System.Data.Common;

namespace DentalClinic.Modules.IdentityAccess.Contracts;

/// <summary>
/// Re-reads a staff member's access INSIDE the caller's open PostgreSQL transaction (same database, see
/// <c>IStaffPatientRegistry</c> precedent). The account row is share-locked until that transaction ends; every role,
/// doctor-link, disable, reset or revocation change locks the same row exclusively first, so no such change can commit
/// between this check and the caller's commit (no stale privilege). Touches only <c>identity_access</c>.
/// </summary>
public interface IStaffAccessGuard
{
    /// <summary>
    /// The current access of (account, session), or null when the session is revoked/expired, the account disabled, its
    /// security stamp rotated since the session started, or it holds no role.
    /// </summary>
    Task<StaffAccessSnapshot?> RevalidateAsync(Guid staffAccountId, Guid sessionId, DbTransaction transaction, CancellationToken cancellationToken);

    /// <summary>
    /// For owner-run commands, which have an actor account but no session: true when that account is active and its
    /// current roles grant <paramref name="permission"/>. The account row is share-locked until the caller's transaction
    /// ends, exactly as for <see cref="RevalidateAsync"/>.
    /// </summary>
    Task<bool> RevalidateActorAsync(Guid staffAccountId, string permission, DbTransaction transaction, CancellationToken cancellationToken);
}

/// <summary>
/// Append-only access audit (<c>identity_access.access_audit</c>, FR-AUTH-04). Ids and codes only: never a patient name,
/// phone, free text, search value, credential or token.
/// </summary>
public interface IAccessAudit
{
    /// <summary>
    /// Writes the entry in the CALLER's transaction (audited writes): it commits or rolls back with the change. A
    /// failure throws, so the caller's transaction fails and nothing partial is committed.
    /// </summary>
    Task RecordAsync(AccessAuditEntry entry, DbTransaction transaction, CancellationToken cancellationToken);

    /// <summary>
    /// Writes and COMMITS the entry in its own transaction (audited reads and denials), before any protected data is
    /// returned. Throws <see cref="AccessAuditUnavailableException"/> when it cannot; callers answer
    /// <c>503 audit.unavailable</c> without data.
    /// </summary>
    Task RecordCommittedAsync(AccessAuditEntry entry, CancellationToken cancellationToken);
}

/// <param name="Permission">The permission that was exercised or missing.</param>
/// <param name="Action">One of <see cref="AccessAuditActions"/>.</param>
/// <param name="ResourceType">One of <see cref="AccessAuditResources"/>, or null.</param>
/// <param name="ResourceId">Opaque id of the resource, or null (lists).</param>
/// <param name="Outcome">One of <see cref="AccessAuditOutcomes"/>.</param>
/// <param name="Route">The route TEMPLATE with method (e.g. <c>GET /api/admin/appointments/{reference}</c>), never a concrete URL or query.</param>
/// <param name="Detail">Short code (role name, target status, doctor id): lower-case letters, digits, '.', '_', ':' and '-' only.</param>
public sealed record AccessAuditEntry(
    Guid? StaffAccountId,
    Guid? SessionId,
    string? Permission,
    string Action,
    string? ResourceType,
    Guid? ResourceId,
    string Outcome,
    string? Route,
    string? Detail = null);

public static class AccessAuditActions
{
    public const string Request = "request";
    public const string List = "list";
    public const string Read = "read";
    public const string Create = "create";
    public const string Release = "release";
    public const string StatusChange = "status_change";
    public const string Cancel = "cancel";
    public const string Reschedule = "reschedule";
    public const string GrantRole = "grant_role";
    public const string RevokeRole = "revoke_role";
    public const string LinkDoctor = "link_doctor";
    public const string UnlinkDoctor = "unlink_doctor";
    public const string BootstrapOwner = "bootstrap_owner";
    public const string ProvisionAccount = "provision_account";
    public const string DisableAccount = "disable_account";
    public const string EnableAccount = "enable_account";
    public const string ResetPassword = "reset_password";
    public const string RevokeSessions = "revoke_sessions";

    public static readonly IReadOnlyList<string> All =
    [
        Request, List, Read, Create, Release, StatusChange, Cancel, Reschedule, GrantRole, RevokeRole, LinkDoctor, UnlinkDoctor,
        BootstrapOwner, ProvisionAccount, DisableAccount, EnableAccount, ResetPassword, RevokeSessions,
    ];
}

public static class AccessAuditResources
{
    public const string Appointment = "appointment";
    public const string CalendarBlock = "calendar_block";
    public const string StaffAccount = "staff_account";
    public const string AccessAudit = "access_audit";

    // EDHR-002B. Resource ids of every type starting with "patient" are shown only to viewers holding patients.read.
    public const string Patient = "patient";
    public const string PatientChannel = "patient_channel";
    public const string PatientReview = "patient_review";
}

/// <summary>Formats the audit <c>route</c> value: HTTP method + route TEMPLATE, never a concrete path or query.</summary>
public static class AccessAuditRoute
{
    private const string Allowed = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789/{}_.:-";

    /// <summary>Null when the template is missing or outside the audit column's character set.</summary>
    public static string? Of(string method, string? routeTemplate)
    {
        if (string.IsNullOrEmpty(routeTemplate) || method is not ("GET" or "POST" or "PUT" or "DELETE" or "PATCH"))
        {
            return null;
        }

        var template = routeTemplate.StartsWith('/') ? routeTemplate : "/" + routeTemplate;
        return template.Length <= 150 && template.All(c => Allowed.Contains(c)) ? $"{method} {template}" : null;
    }
}

public static class AccessAuditOutcomes
{
    public const string Allowed = "allowed";
    public const string Denied = "denied";
}

/// <summary>The access audit could not be written: the request must fail closed (<c>503 audit.unavailable</c>).</summary>
public sealed class AccessAuditUnavailableException(string message, Exception? inner) : Exception(message, inner)
{
    public const string ProblemCode = "audit.unavailable";
}
