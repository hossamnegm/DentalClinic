using System.Data.Common;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.IdentityAccess.Domain;
using DentalClinic.Modules.IdentityAccess.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DentalClinic.Modules.IdentityAccess.Access;

/// <summary>
/// Implementation of <see cref="IStaffAccessGuard"/>: three statements on the CALLER's connection and transaction.
/// <list type="number">
/// <item>account + session, <c>FOR SHARE OF</c> the account row: role/link/disable/reset/revocation commands lock that
///   row <c>FOR UPDATE</c> before changing anything (see <c>AdminCli</c>), so they wait for the caller's commit, and
///   a change committed earlier is seen here (READ COMMITTED re-reads the locked row);</item>
/// <item>the active role assignments;</item>
/// <item>the active doctor link.</item>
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

        var now = clock.GetUtcNow().UtcDateTime;
        await using (var account = new NpgsqlCommand(
            "SELECT a.is_active, a.security_stamp, s.security_stamp, s.revoked_at_utc, s.idle_expires_at_utc, s.absolute_expires_at_utc " +
            "FROM identity_access.staff_accounts a JOIN identity_access.staff_sessions s ON s.staff_account_id = a.id " +
            "WHERE a.id = @account AND s.id = @session FOR SHARE OF a", connection, npgsql))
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

        var roles = new List<string>();
        await using (var select = new NpgsqlCommand(
            "SELECT role FROM identity_access.staff_role_assignments WHERE staff_account_id = @account AND revoked_at_utc IS NULL", connection, npgsql))
        {
            select.Parameters.AddWithValue("account", staffAccountId);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                roles.Add(reader.GetString(0));
            }
        }

        Guid? doctorId;
        await using (var link = new NpgsqlCommand(
            "SELECT doctor_id FROM identity_access.staff_doctor_links WHERE staff_account_id = @account AND unlinked_at_utc IS NULL", connection, npgsql))
        {
            link.Parameters.AddWithValue("account", staffAccountId);
            doctorId = await link.ExecuteScalarAsync(cancellationToken) as Guid?;
        }

        return StaffAccessLoader.Snapshot(staffAccountId, sessionId, roles, doctorId);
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
