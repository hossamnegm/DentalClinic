using System.Globalization;
using System.Text;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.IdentityAccess.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.IdentityAccess.Access;

/// <summary>
/// One access audit row as the audit viewer shows it: ids and codes only. <see cref="ResourceId"/> of an
/// <c>appointment</c> is withheld unless the viewer also holds <c>appointments.read</c>, and of any <c>patient…</c>
/// resource unless the viewer holds <c>patients.read</c>.
/// </summary>
public sealed record AccessAuditItem(
    Guid Id,
    DateTime OccurredAtUtc,
    string ActorKind,
    Guid? StaffAccountId,
    Guid? SessionId,
    string? Permission,
    string Action,
    string? ResourceType,
    Guid? ResourceId,
    string Outcome,
    string? Route,
    string? Detail);

public sealed record AccessAuditPage(IReadOnlyList<AccessAuditItem> Items, string? NextCursor);

/// <summary>
/// <c>GET /api/admin/audit/access?limit=&amp;cursor=&amp;staffAccountId=&amp;outcome=&amp;action=</c> (EDHR-002A, FR-AUTH-04):
/// <c>audit.read</c> only; newest first, keyset cursor, at most <see cref="MaxLimit"/> rows; filters are exact codes or
/// ids (no free-text search). The query is itself audited (committed before the page is returned; else 503).
/// </summary>
internal static class AccessAuditEndpoints
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 100;

    public static void Map(IEndpointRouteBuilder admin) =>
        admin.MapGet("/audit/access", ListAsync).WithTags("Admin audit").WithMetadata(StaffEndpointAccess.Require(StaffPermissions.AuditRead));

    internal static async Task<IResult> ListAsync(
        int? limit, string? cursor, string? staffAccountId, string? outcome, string? action,
        HttpContext http, IdentityAccessDbContext db, IAccessAudit audit, CancellationToken cancellationToken)
    {
        var access = StaffAccessSnapshot.From(http.Items)!; // the endpoint's declared permission guaranteed a snapshot
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var size = limit ?? DefaultLimit;
        if (size is < 1 or > MaxLimit)
        {
            errors["limit"] = [$"limit must be 1-{MaxLimit}."];
        }

        (DateTime At, Guid Id)? after = null;
        if (cursor is not null)
        {
            if (Decode(cursor) is { } decoded)
            {
                after = decoded;
            }
            else
            {
                errors["cursor"] = ["cursor is invalid."];
            }
        }

        Guid? staff = null;
        if (staffAccountId is not null)
        {
            if (Guid.TryParseExact(staffAccountId, "D", out var parsed))
            {
                staff = parsed;
            }
            else
            {
                errors["staffAccountId"] = ["staffAccountId must be a UUID."];
            }
        }

        if (outcome is not null and not (AccessAuditOutcomes.Allowed or AccessAuditOutcomes.Denied))
        {
            errors["outcome"] = ["outcome must be allowed or denied."];
        }

        if (action is not null && !AccessAuditActions.All.Contains(action))
        {
            errors["action"] = ["action is not a known audit action."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.Problem(detail: "One or more query parameters are invalid.", statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid audit query.",
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "audit.invalid_query", ["errors"] = errors });
        }

        var query = db.AccessAudit.AsNoTracking();
        if (staff is { } s)
        {
            query = query.Where(e => e.StaffAccountId == s);
        }

        if (outcome is not null)
        {
            query = query.Where(e => e.Outcome == outcome);
        }

        if (action is not null)
        {
            query = query.Where(e => e.Action == action);
        }

        if (after is { } c)
        {
            query = query.Where(e => e.OccurredAtUtc < c.At || (e.OccurredAtUtc == c.At && e.Id.CompareTo(c.Id) < 0));
        }

        var rows = await query.OrderByDescending(e => e.OccurredAtUtc).ThenByDescending(e => e.Id).Take(size + 1).ToListAsync(cancellationToken);
        var page = rows.Take(size).ToList();
        var next = rows.Count > size ? Encode(page[^1].OccurredAtUtc, page[^1].Id) : null;
        var showAppointmentIds = access.Has(StaffPermissions.AppointmentsRead);
        var showPatientIds = access.Has(StaffPermissions.PatientsRead);
        bool Withheld(string? resourceType) =>
            (resourceType == AccessAuditResources.Appointment && !showAppointmentIds)
            || (resourceType?.StartsWith(AccessAuditResources.Patient, StringComparison.Ordinal) == true && !showPatientIds);

        // Querying the audit is itself audited, and committed BEFORE the page leaves the server.
        await audit.RecordCommittedAsync(new AccessAuditEntry(
            access.StaffAccountId, access.SessionId, StaffPermissions.AuditRead, AccessAuditActions.List, AccessAuditResources.AccessAudit, null,
            AccessAuditOutcomes.Allowed, AccessAuditRoute.Of("GET", "/api/admin/audit/access")), cancellationToken);

        return TypedResults.Ok(new AccessAuditPage(
            [.. page.Select(e => new AccessAuditItem(
                e.Id, e.OccurredAtUtc, e.ActorKind, e.StaffAccountId, e.SessionId, e.Permission, e.Action, e.ResourceType,
                Withheld(e.ResourceType) ? null : e.ResourceId,
                e.Outcome, e.Route, e.Detail))],
            next));
    }

    private static string Encode(DateTime at, Guid id) =>
        Convert.ToBase64String(Encoding.ASCII.GetBytes($"{at.Ticks}:{id:N}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static (DateTime At, Guid Id)? Decode(string cursor)
    {
        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - (padded.Length % 4)) % 4);
            var parts = Encoding.ASCII.GetString(Convert.FromBase64String(padded)).Split(':');
            return parts.Length == 2 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                   && ticks is > 0 && ticks <= DateTime.MaxValue.Ticks && Guid.TryParseExact(parts[1], "N", out var id)
                ? (new DateTime(ticks, DateTimeKind.Utc), id)
                : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
