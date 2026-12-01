using System.Data.Common;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.IdentityAccess.Domain;
using DentalClinic.Modules.IdentityAccess.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DentalClinic.Modules.IdentityAccess.Access;

/// <summary>
/// Implementation of <see cref="IStaffAccessGuard"/> on the CALLER's connection and transaction (READ COMMITTED).
/// <list type="number">
/// <item>locks the account row <c>FOR SHARE</c>, as a statement of its own. Role, link, disable, reset, revocation and
///   logout all lock that row <c>FOR UPDATE</c> before changing anything, so they wait for the caller's commit;</item>
/// <item>only then reads the account and session, the active roles and the active doctor link. Each statement takes a new
///   snapshot, so everything committed before the lock was granted is seen. (A join carrying the locking clause would not
///   re-read the session row, and logout changes the session, not the account.)</item>
/// </list>
/// </summary>
internal sealed class StaffAccessGuard(TimeProvider clock) : IStaffAccessGuard
{
    public async Task<StaffAccessSnapshot?> RevalidateAsync(Guid staffAccountId, Guid sessionId, DbTransaction transaction, CancellationToken cancellationToken)
    {
        if (transaction is not NpgsqlTransaction { Connection: { } connection } npgsql)
        {
            throw new ArgumentException("An open PostgreSQL transaction of the same database is required.", nameof(transaction));
        }

        if (!await LockAccountSharedAsync(connection, npgsql, staffAccountId, cancellationToken))
        {
            return null;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        await using (var account = new NpgsqlCommand(
            "SELECT a.is_active, a.security_stamp, s.security_stamp, s.revoked_at_utc, s.idle_expires_at_utc, s.absolute_expires_at_utc " +
            "FROM identity_access.staff_accounts a JOIN identity_access.staff_sessions s ON s.staff_account_id = a.id " +
            "WHERE a.id = @account AND s.id = @session", connection, npgsql))
        {
            account.Parameters.AddWithValue("account", staffAccountId);
            account.Parameters.AddWithValue("session", sessionId);
            await using var reader = await account.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)
                || !reader.GetBoolean(0)
                || !string.Equals(reader.GetString(1), reader.GetString(2), StringComparison.Ordinal)
                || !reader.IsDBNull(3)
                || reader.GetDateTime(4) <= now
                || reader.GetDateTime(5) <= now)
            {
                return null;
            }
        }

        var roles = await RolesAsync(connection, npgsql, staffAccountId, cancellationToken);

        Guid? doctorId;
        await using (var link = new NpgsqlCommand(
            "SELECT doctor_id FROM identity_access.staff_doctor_links WHERE staff_account_id = @account AND unlinked_at_utc IS NULL", connection, npgsql))
        {
            link.Parameters.AddWithValue("account", staffAccountId);
            doctorId = await link.ExecuteScalarAsync(cancellationToken) as Guid?;
        }

        return StaffAccessLoader.Snapshot(staffAccountId, sessionId, roles, doctorId);
    }

    public async Task<bool> RevalidateActorAsync(Guid staffAccountId, string permission, DbTransaction transaction, CancellationToken cancellationToken)
    {
        if (transaction is not NpgsqlTransaction { Connection: { } connection } npgsql)
        {
            throw new ArgumentException("An open PostgreSQL transaction of the same database is required.", nameof(transaction));
        }

        if (!await LockAccountSharedAsync(connection, npgsql, staffAccountId, cancellationToken))
        {
            return false;
        }

        await using (var active = new NpgsqlCommand("SELECT is_active FROM identity_access.staff_accounts WHERE id = @account", connection, npgsql))
        {
            active.Parameters.AddWithValue("account", staffAccountId);
            if (await active.ExecuteScalarAsync(cancellationToken) is not true)
            {
                return false;
            }
        }

        return RolePermissions.Union(await RolesAsync(connection, npgsql, staffAccountId, cancellationToken)).Contains(permission);
    }

    private static async Task<bool> LockAccountSharedAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid staffAccountId, CancellationToken cancellationToken)
    {
        await using var lockRow = new NpgsqlCommand("SELECT id FROM identity_access.staff_accounts WHERE id = @account FOR SHARE", connection, transaction);
        lockRow.Parameters.AddWithValue("account", staffAccountId);
        return await lockRow.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<List<string>> RolesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid staffAccountId, CancellationToken cancellationToken)
    {
        var roles = new List<string>();
        await using var select = new NpgsqlCommand(
            "SELECT role FROM identity_access.staff_role_assignments WHERE staff_account_id = @account AND revoked_at_utc IS NULL", connection, transaction);
        select.Parameters.AddWithValue("account", staffAccountId);
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            roles.Add(reader.GetString(0));
        }

        return roles;
    }
}

/// <summary>Loads an account's CURRENT roles and doctor link (EF, outside any caller transaction).</summary>
internal static class StaffAccessLoader
{
    public static async Task<(List<string> Roles, Guid? LinkedDoctorId)> LoadAsync(IdentityAccessDbContext db, Guid accountId, CancellationToken cancellationToken)
    {
        var roles = await db.StaffRoleAssignments.AsNoTracking()
            .Where(r => r.StaffAccountId == accountId && r.RevokedAtUtc == null)
            .Select(r => r.Role)
            .ToListAsync(cancellationToken);
        var doctor = await db.StaffDoctorLinks.AsNoTracking()
            .Where(l => l.StaffAccountId == accountId && l.UnlinkedAtUtc == null)
            .Select(l => (Guid?)l.DoctorId)
            .SingleOrDefaultAsync(cancellationToken);
        return (roles, doctor);
    }

    /// <summary>Null when no KNOWN active role remains: such an account authenticates to nothing (default-deny).</summary>
    public static StaffAccessSnapshot? Snapshot(Guid accountId, Guid sessionId, IEnumerable<string> roles, Guid? linkedDoctorId)
    {
        var known = roles.Where(StaffRoles.IsKnown).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return known.Count == 0 ? null : new StaffAccessSnapshot(accountId, sessionId, known, RolePermissions.Union(known), linkedDoctorId);
    }
}
