using System.Text;
using System.Text.RegularExpressions;
using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.IdentityAccess.Auth;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.IdentityAccess.Domain;
using DentalClinic.Modules.IdentityAccess.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Modules.IdentityAccess.Cli;

/// <summary>Reads a secret without echoing it and without taking it from command-line arguments.</summary>
public interface ISecretReader
{
    string? ReadSecret(string prompt);
}

/// <summary>Interactive console: characters are not echoed. Redirected stdin (automation): one line per secret.</summary>
public sealed class ConsoleSecretReader : ISecretReader
{
    public string? ReadSecret(string prompt)
    {
        Console.Error.Write(prompt);
        if (Console.IsInputRedirected)
        {
            return Console.In.ReadLine();
        }

        var buffer = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                return buffer.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (buffer.Length > 0)
                {
                    buffer.Length--;
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                buffer.Append(key.KeyChar);
            }
        }
    }
}

/// <summary>
/// Owner-run, offline admin account commands (DEC-018, EDHR-002A / OD-AUTH-04: CLI only, no HTTP account API, no
/// default account, no seed). Invoked as <c>dotnet run --project src/backend/DentalClinic.Api -- admin &lt;command&gt;</c>:
/// the host runs the command against the configured database and exits WITHOUT starting the web server. The actor is
/// the trusted host operator (whoever can run commands with database access); audit rows record exactly that
/// (<c>host_operator</c>), never an invented staff account.
/// <list type="bullet">
/// <item><c>provision --username U --display-name "N" [--role R ...]</c>: creates the account with the given roles
///   (<c>clinic_admin</c>, <c>receptionist</c>, <c>doctor</c>). Backward compatible: without <c>--role</c> the account
///   gets exactly <c>clinic_admin</c> (the pre-EDHR behaviour), which is printed. <c>owner</c> is never provisioned
///   directly: use <c>bootstrap-owner</c> / <c>grant-role</c>.</item>
/// <item><c>reset-password</c>, <c>disable</c>, <c>enable</c>, <c>revoke-sessions</c> (as before; disable is refused
///   for the last active <c>accounts.manage</c> holder).</item>
/// <item><c>grant-role</c> / <c>revoke-role --role R</c>, <c>link-doctor --doctor ID</c>, <c>unlink-doctor</c>: print a
///   preview of the effective change; they apply only with <c>--confirm U</c> (the same username). Idempotent: a no-op
///   changes nothing and keeps sessions.</item>
/// <item><c>bootstrap-owner --username U --confirm U</c>: deliberate first-owner grant; refused once any active
///   <c>accounts.manage</c> holder exists.</item>
/// <item><c>show-access --username U</c>: roles, effective permissions, doctor link.</item>
/// </list>
/// Every access change locks the account row (<c>FOR UPDATE</c>), rotates its security stamp and revokes its sessions
/// in the SAME transaction as the change and its audit rows (sessions end on their next request). Changes that can
/// remove an <c>accounts.manage</c> holder also take one transaction-wide advisory lock, so concurrent removals are
/// serialized across accounts and at least one active holder always remains once one exists.
/// Passwords are read without echo (or one line per prompt from redirected stdin), checked against
/// <see cref="PasswordPolicy"/>, confirmed, hashed and never printed or logged.
/// </summary>
public static partial class AdminCli
{
    public const string CommandName = "admin";

    private const string CliRoute = "CLI admin/";

    public static bool IsAdminCommand(string[] args) => args.Length > 0 && args[0] == CommandName;

    /// <summary>
    /// Exit codes: 0 success (including previews and no-op retries), 1 usage error, 2 refused (exists / not found /
    /// weak password / mismatch / last owner / conflicting link / concurrent change). A refusal changes nothing.
    /// </summary>
    public static async Task<int> RunAsync(string[] args, IServiceProvider services, ISecretReader secrets, TextWriter output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        var command = args.Length > 1 ? args[1] : string.Empty;
        var username = Option(args, "--username");
        if (username is null || !UsernameFormat().IsMatch(AdminSignInService.Normalize(username)))
        {
            output.WriteLine(Usage);
            return 1;
        }

        username = AdminSignInService.Normalize(username);
        await using var scope = services.CreateAsyncScope();
        var context = new CliContext(
            scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>(),
            scope.ServiceProvider.GetRequiredService<IPasswordHasher<StaffAccount>>(),
            scope.ServiceProvider,
            scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime,
            username, args, secrets, output);

        try
        {
            return command switch
            {
                "provision" => await ProvisionAsync(context, cancellationToken),
                "reset-password" => await ResetPasswordAsync(context, cancellationToken),
                "disable" => await SetActiveAsync(context, enable: false, cancellationToken),
                "enable" => await SetActiveAsync(context, enable: true, cancellationToken),
                "revoke-sessions" => await RevokeSessionsAsync(context, cancellationToken),
                "grant-role" => await ChangeRoleAsync(context, grant: true, cancellationToken),
                "revoke-role" => await ChangeRoleAsync(context, grant: false, cancellationToken),
                "link-doctor" => await LinkDoctorAsync(context, cancellationToken),
                "unlink-doctor" => await UnlinkDoctorAsync(context, cancellationToken),
                "bootstrap-owner" => await BootstrapOwnerAsync(context, cancellationToken),
                "show-access" => await ShowAccessAsync(context, cancellationToken),
                _ => Usage1(output),
            };
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } unique)
        {
            output.WriteLine(unique.ConstraintName switch
            {
                "ux_staff_doctor_links_active_doctor" => "That doctor was linked to another account concurrently. Nothing was changed.",
                "ux_staff_doctor_links_active_account" => "This account was linked to a doctor concurrently. Nothing was changed.",
                "ix_staff_accounts_username" => $"Account '{username}' was created concurrently by another command. Nothing was changed.",
                _ => "A concurrent change conflicted with this command. Nothing was changed.",
            });
            return 2;
        }
    }

    /// <summary>
    /// The id of the ACTIVE account with this username whose CURRENT roles grant <paramref name="permission"/>, or null.
    /// The host uses it to attribute other modules' owner-run commands (MVP-013 clinic provisioning needs
    /// <c>clinic.configure</c>) to a real staff account. The legacy role column is not consulted.
    /// </summary>
    public static async Task<Guid?> FindActiveStaffWithPermissionAsync(IServiceProvider services, string username, string permission, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(username);
        var normalized = AdminSignInService.Normalize(username);
        if (!UsernameFormat().IsMatch(normalized) || !StaffPermissions.All.Contains(permission))
        {
            return null;
        }

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var account = await db.StaffAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.Username == normalized && a.IsActive, cancellationToken);
        if (account is null)
        {
            return null;
        }

        var (roles, _) = await Access.StaffAccessLoader.LoadAsync(db, account.Id, cancellationToken);
        return RolePermissions.Union(roles).Contains(permission) ? account.Id : null;
    }

    private sealed record CliContext(
        IdentityAccessDbContext Db, IPasswordHasher<StaffAccount> Hasher, IServiceProvider Services, DateTime Now, string Username,
        string[] Args, ISecretReader Secrets, TextWriter Output);

    // ------------------------------------------------------------------ provisioning and credentials

    private static async Task<int> ProvisionAsync(CliContext c, CancellationToken ct)
    {
        var displayName = Option(c.Args, "--display-name")?.Trim();
        if (string.IsNullOrEmpty(displayName) || displayName.Length > StaffAccount.DisplayNameMaxLength)
        {
            c.Output.WriteLine("--display-name is required (1-100 characters).");
            return 1;
        }

        var requested = Options(c.Args, "--role");
        if (requested.Any(r => !StaffRoles.IsKnown(r)))
        {
            c.Output.WriteLine($"Unknown role. Roles: {string.Join(", ", StaffRoles.All)}. Nothing was changed.");
            return 1;
        }

        if (requested.Contains(StaffRoles.Owner))
        {
            c.Output.WriteLine("The owner role is never provisioned directly: provision the account, then use 'bootstrap-owner' (first owner) or 'grant-role --role owner'. Nothing was changed.");
            return 2;
        }

        // Backward compatible default (documented): no --role means exactly the pre-EDHR clinic_admin role.
        var roles = requested.Count == 0 ? [StaffRoles.ClinicAdmin] : requested.Distinct(StringComparer.Ordinal).ToList();
        if (await c.Db.StaffAccounts.AnyAsync(a => a.Username == c.Username, ct))
        {
            c.Output.WriteLine($"Account '{c.Username}' already exists. Nothing was changed. Use 'reset-password' to change its password or 'grant-role' to add a role.");
            return 2;
        }

        if (ReadNewPassword(c.Secrets, c.Username, c.Output) is not { } password)
        {
            return 2;
        }

        // The legacy column keeps its only allowed value; it is NOT authoritative (roles live in staff_role_assignments).
        var account = new StaffAccount(Guid.CreateVersion7(), c.Username, displayName, StaffRoles.ClinicAdmin, c.Now);
        account.SetPasswordHash(c.Hasher.HashPassword(account, password), c.Now);
        c.Db.StaffAccounts.Add(account);
        c.Db.SecurityAuditEvents.Add(new SecurityAuditEvent(AuditEvents.AccountProvisioned, account.Id, null, c.Now));
        c.Db.AccessAudit.Add(HostAudit(StaffPermissions.AccountsManage, AccessAuditActions.ProvisionAccount, account.Id, "provision", null, c.Now));
        foreach (var role in roles)
        {
            c.Db.StaffRoleAssignments.Add(new StaffRoleAssignment(account.Id, role, StaffRoleAssignment.ByHostOperator, c.Now));
            c.Db.AccessAudit.Add(HostAudit(StaffPermissions.AccountsManage, AccessAuditActions.GrantRole, account.Id, "provision", role, c.Now));
        }

        await c.Db.SaveChangesAsync(ct); // one implicit transaction: account, roles and audit together
        c.Output.WriteLine($"Created admin account '{c.Username}' with role(s) {string.Join(", ", roles)}{(requested.Count == 0 ? " (default: no --role given)" : string.Empty)}.");
        return 0;
    }

    private static async Task<int> ResetPasswordAsync(CliContext c, CancellationToken ct)
    {
        if (!await ExistsAsync(c, ct) || ReadNewPassword(c.Secrets, c.Username, c.Output) is not { } password)
        {
            return 2;
        }

        await using var tx = await c.Db.Database.BeginTransactionAsync(ct);
        var account = await LockAccountAsync(c, ct);
        account!.SetPasswordHash(c.Hasher.HashPassword(account, password), c.Now);
        await RevokeAllAsync(c.Db, account.Id, "password_reset", c.Now, ct);
        c.Db.SecurityAuditEvents.Add(new SecurityAuditEvent(AuditEvents.PasswordReset, account.Id, null, c.Now));
        c.Db.AccessAudit.Add(HostAudit(StaffPermissions.AccountsManage, AccessAuditActions.ResetPassword, account.Id, "reset-password", null, c.Now));
        await c.Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        c.Output.WriteLine($"Password changed for '{c.Username}'. All of its sessions were signed out.");
        return 0;
    }

    private static async Task<int> SetActiveAsync(CliContext c, bool enable, CancellationToken ct)
    {
        await using var tx = await c.Db.Database.BeginTransactionAsync(ct);
        await LockAccountsManageAsync(c.Db, ct);
        if (await LockAccountAsync(c, ct) is not { } account)
        {
            return NotFound(c);
        }

        if (!enable && await IsLastAccountsManagerAsync(c.Db, account.Id, ct))
        {
            c.Output.WriteLine($"Refused: '{c.Username}' is the last active account with accounts.manage (owner). Grant another owner first. Nothing was changed.");
            return 2;
        }

        account.SetActive(enable, c.Now);
        if (!enable)
        {
            await RevokeAllAsync(c.Db, account.Id, "account_disabled", c.Now, ct);
        }

        c.Db.SecurityAuditEvents.Add(new SecurityAuditEvent(enable ? AuditEvents.AccountEnabled : AuditEvents.AccountDisabled, account.Id, null, c.Now));
        c.Db.AccessAudit.Add(HostAudit(StaffPermissions.AccountsManage, enable ? AccessAuditActions.EnableAccount : AccessAuditActions.DisableAccount,
            account.Id, enable ? "enable" : "disable", null, c.Now));
        await c.Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        c.Output.WriteLine(enable ? $"Account '{c.Username}' enabled." : $"Account '{c.Username}' disabled and signed out everywhere.");
        return 0;
    }

    private static async Task<int> RevokeSessionsAsync(CliContext c, CancellationToken ct)
    {
        await using var tx = await c.Db.Database.BeginTransactionAsync(ct);
        if (await LockAccountAsync(c, ct) is not { } account)
        {
            return NotFound(c);
        }

        account.RotateSecurityStamp(c.Now);
        await RevokeAllAsync(c.Db, account.Id, "revoked_by_owner", c.Now, ct);
        c.Db.SecurityAuditEvents.Add(new SecurityAuditEvent(AuditEvents.SessionsRevoked, account.Id, null, c.Now));
        c.Db.AccessAudit.Add(HostAudit(StaffPermissions.AccountsManage, AccessAuditActions.RevokeSessions, account.Id, "revoke-sessions", null, c.Now));
        await c.Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        c.Output.WriteLine($"All sessions of '{c.Username}' were signed out.");
        return 0;
    }

    // ------------------------------------------------------------------ roles

    private static async Task<int> ChangeRoleAsync(CliContext c, bool grant, CancellationToken ct)
    {
        var role = Option(c.Args, "--role");
        if (!StaffRoles.IsKnown(role))
        {
            c.Output.WriteLine($"--role is required: one of {string.Join(", ", StaffRoles.All)}. Nothing was changed.");
            return 1;
        }

        var verb = grant ? "grant-role" : "revoke-role";
        await using var tx = await c.Db.Database.BeginTransactionAsync(ct);
        await LockAccountsManageAsync(c.Db, ct); // owner grants/revocations change the set of accounts.manage holders
        if (await LockAccountAsync(c, ct) is not { } account)
        {
            return NotFound(c);
        }

        var (roles, link) = await Access.StaffAccessLoader.LoadAsync(c.Db, account.Id, ct);
        var holds = roles.Contains(role!, StringComparer.Ordinal);
        if (holds == grant)
        {
            c.Output.WriteLine(grant
                ? $"'{c.Username}' already holds {role}. Nothing was changed (sessions kept)."
                : $"'{c.Username}' does not hold {role}. Nothing was changed (sessions kept).");
            return 0;
        }

        if (grant && role == StaffRoles.Owner && await CountAccountsManagersAsync(c.Db, null, ct) == 0)
        {
            c.Output.WriteLine("No owner exists yet: the first owner is granted only with 'bootstrap-owner --username U --confirm U'. Nothing was changed.");
            return 2;
        }

        if (!grant && role == StaffRoles.Owner && account.IsActive && await IsLastAccountsManagerAsync(c.Db, account.Id, ct))
        {
            c.Output.WriteLine($"Refused: '{c.Username}' is the last active account with accounts.manage (owner). Grant another owner first. Nothing was changed.");
            return 2;
        }

        var after = grant ? [.. roles, role!] : roles.Where(r => r != role).ToList();
        Preview(c, account, roles, after, link);
        if (!Confirmed(c))
        {
            return Previewed(c, $"{verb} --role {role}");
        }

        if (grant)
        {
            c.Db.StaffRoleAssignments.Add(new StaffRoleAssignment(account.Id, role!, StaffRoleAssignment.ByHostOperator, c.Now));
        }
        else
        {
            var active = await c.Db.StaffRoleAssignments.SingleAsync(r => r.StaffAccountId == account.Id && r.Role == role && r.RevokedAtUtc == null, ct);
            active.Revoke(StaffRoleAssignment.ByHostOperator, c.Now);
        }

        await EndSessionsAsync(c, account, "access_changed", ct);
        c.Db.SecurityAuditEvents.Add(new SecurityAuditEvent(grant ? AuditEvents.RoleGranted : AuditEvents.RoleRevoked, account.Id, null, c.Now));
        c.Db.AccessAudit.Add(HostAudit(StaffPermissions.AccountsManage, grant ? AccessAuditActions.GrantRole : AccessAuditActions.RevokeRole, account.Id, verb, role, c.Now));
        await c.Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        c.Output.WriteLine($"{(grant ? "Granted" : "Revoked")} {role} {(grant ? "to" : "from")} '{c.Username}'. Its sessions were signed out.");
        return 0;
    }

    private static async Task<int> BootstrapOwnerAsync(CliContext c, CancellationToken ct)
    {
        await using var tx = await c.Db.Database.BeginTransactionAsync(ct);
        await LockAccountsManageAsync(c.Db, ct); // two concurrent bootstraps: exactly one can find no owner
        if (await LockAccountAsync(c, ct) is not { } account)
        {
            return NotFound(c);
        }

        if (await CountAccountsManagersAsync(c.Db, null, ct) > 0)
        {
            c.Output.WriteLine("An active owner (accounts.manage) already exists: bootstrap is only for the first owner. Use 'grant-role --role owner'. Nothing was changed.");
            return 2;
        }

        if (!account.IsActive)
        {
            c.Output.WriteLine($"'{c.Username}' is disabled; enable it first. Nothing was changed.");
            return 2;
        }

        var (roles, link) = await Access.StaffAccessLoader.LoadAsync(c.Db, account.Id, ct);
        Preview(c, account, roles, roles.Contains(StaffRoles.Owner) ? roles : [.. roles, StaffRoles.Owner], link);
        if (!Confirmed(c))
        {
            return Previewed(c, "bootstrap-owner");
        }

        if (!roles.Contains(StaffRoles.Owner))
        {
            c.Db.StaffRoleAssignments.Add(new StaffRoleAssignment(account.Id, StaffRoles.Owner, StaffRoleAssignment.ByHostOperator, c.Now));
        }

        await EndSessionsAsync(c, account, "access_changed", ct);
        c.Db.SecurityAuditEvents.Add(new SecurityAuditEvent(AuditEvents.OwnerBootstrapped, account.Id, null, c.Now));
        c.Db.AccessAudit.Add(HostAudit(StaffPermissions.AccountsManage, AccessAuditActions.BootstrapOwner, account.Id, "bootstrap-owner", StaffRoles.Owner, c.Now));
        await c.Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        c.Output.WriteLine($"'{c.Username}' is now the first owner (accounts.manage, audit.read). Its sessions were signed out.");
        return 0;
    }

    // ------------------------------------------------------------------ doctor links

    private static async Task<int> LinkDoctorAsync(CliContext c, CancellationToken ct)
    {
        if (!Guid.TryParseExact(Option(c.Args, "--doctor"), "D", out var doctorId) || doctorId == Guid.Empty)
        {
            c.Output.WriteLine("--doctor <doctor id (UUID)> is required. Nothing was changed.");
            return 1;
        }

        var status = await c.Services.GetRequiredService<IClinicDoctorStatusReader>().GetDoctorStatusAsync(doctorId, ct);
        if (status != ClinicDoctorStatus.Active)
        {
            c.Output.WriteLine(status == ClinicDoctorStatus.NotFound
                ? "No doctor has this id. Nothing was changed."
                : "This doctor is inactive; activate the doctor first. Nothing was changed.");
            return 2;
        }

        await using var tx = await c.Db.Database.BeginTransactionAsync(ct);
        if (await LockAccountAsync(c, ct) is not { } account)
        {
            return NotFound(c);
        }

        var (roles, link) = await Access.StaffAccessLoader.LoadAsync(c.Db, account.Id, ct);
        if (link == doctorId)
        {
            c.Output.WriteLine($"'{c.Username}' is already linked to this doctor. Nothing was changed (sessions kept).");
            return 0;
        }

        if (link is not null)
        {
            c.Output.WriteLine($"'{c.Username}' is linked to another doctor; run 'unlink-doctor' first. Nothing was changed.");
            return 2;
        }

        if (await c.Db.StaffDoctorLinks.AnyAsync(l => l.DoctorId == doctorId && l.UnlinkedAtUtc == null, ct))
        {
            c.Output.WriteLine("This doctor is already linked to another account (at most one active link per doctor). Nothing was changed.");
            return 2;
        }

        Preview(c, account, roles, roles, doctorId);
        if (!roles.Contains(StaffRoles.Doctor))
        {
            c.Output.WriteLine("Note: the account does not hold the doctor role; the link grants nothing until 'grant-role --role doctor'.");
        }

        if (!Confirmed(c))
        {
            return Previewed(c, $"link-doctor --doctor {doctorId:D}");
        }

        c.Db.StaffDoctorLinks.Add(new StaffDoctorLink(account.Id, doctorId, c.Now));
        await EndSessionsAsync(c, account, "access_changed", ct);
        c.Db.SecurityAuditEvents.Add(new SecurityAuditEvent(AuditEvents.DoctorLinked, account.Id, null, c.Now));
        c.Db.AccessAudit.Add(HostAudit(StaffPermissions.AccountsManage, AccessAuditActions.LinkDoctor, account.Id, "link-doctor", doctorId.ToString("D"), c.Now));
        await c.Db.SaveChangesAsync(ct); // ux_staff_doctor_links_active_doctor decides a concurrent link of the same doctor
        await tx.CommitAsync(ct);
        c.Output.WriteLine($"Linked '{c.Username}' to doctor {doctorId:D}. Its sessions were signed out.");
        return 0;
    }

    private static async Task<int> UnlinkDoctorAsync(CliContext c, CancellationToken ct)
    {
        await using var tx = await c.Db.Database.BeginTransactionAsync(ct);
        if (await LockAccountAsync(c, ct) is not { } account)
        {
            return NotFound(c);
        }

        var active = await c.Db.StaffDoctorLinks.SingleOrDefaultAsync(l => l.StaffAccountId == account.Id && l.UnlinkedAtUtc == null, ct);
        if (active is null)
        {
            c.Output.WriteLine($"'{c.Username}' has no doctor link. Nothing was changed (sessions kept).");
            return 0;
        }

        var (roles, _) = await Access.StaffAccessLoader.LoadAsync(c.Db, account.Id, ct);
        Preview(c, account, roles, roles, null);
        if (!Confirmed(c))
        {
            return Previewed(c, "unlink-doctor");
        }

        active.Unlink(c.Now);
        await EndSessionsAsync(c, account, "access_changed", ct);
        c.Db.SecurityAuditEvents.Add(new SecurityAuditEvent(AuditEvents.DoctorUnlinked, account.Id, null, c.Now));
        c.Db.AccessAudit.Add(HostAudit(StaffPermissions.AccountsManage, AccessAuditActions.UnlinkDoctor, account.Id, "unlink-doctor", active.DoctorId.ToString("D"), c.Now));
        await c.Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        c.Output.WriteLine($"Unlinked '{c.Username}' from doctor {active.DoctorId:D}. Its sessions were signed out.");
        return 0;
    }

    private static async Task<int> ShowAccessAsync(CliContext c, CancellationToken ct)
    {
        var account = await c.Db.StaffAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.Username == c.Username, ct);
        if (account is null)
        {
            return NotFound(c);
        }

        var (roles, link) = await Access.StaffAccessLoader.LoadAsync(c.Db, account.Id, ct);
        c.Output.WriteLine($"Account: {account.Username} ({(account.IsActive ? "active" : "disabled")})");
        c.Output.WriteLine($"Roles: {Describe(roles)}");
        c.Output.WriteLine($"Permissions: {Describe(RolePermissions.Union(roles))}");
        if (link is { } doctor)
        {
            var status = await c.Services.GetRequiredService<IClinicDoctorStatusReader>().GetDoctorStatusAsync(doctor, ct);
            c.Output.WriteLine($"Doctor link: {doctor:D} ({status.ToString().ToLowerInvariant()})");
        }
        else
        {
            c.Output.WriteLine("Doctor link: none");
        }

        return 0;
    }

    // ------------------------------------------------------------------ helpers

    private static void Preview(CliContext c, StaffAccount account, IReadOnlyCollection<string> before, IReadOnlyCollection<string> after, Guid? linkAfter)
    {
        var added = RolePermissions.Union(after).Except(RolePermissions.Union(before)).ToList();
        var removed = RolePermissions.Union(before).Except(RolePermissions.Union(after)).ToList();
        c.Output.WriteLine($"Account '{account.Username}' ({(account.IsActive ? "active" : "disabled")}):");
        c.Output.WriteLine($"  roles: {Describe(before)} -> {Describe(after)}");
        c.Output.WriteLine($"  permissions added: {Describe(added)}; removed: {Describe(removed)}");
        c.Output.WriteLine($"  doctor link after: {(linkAfter is { } d ? d.ToString("D") : "none")}");
        c.Output.WriteLine("  all of its sessions will be signed out.");
    }

    private static string Describe(IEnumerable<string> values)
    {
        var list = values.Order(StringComparer.Ordinal).ToList();
        return list.Count == 0 ? "(none)" : string.Join(", ", list);
    }

    private static bool Confirmed(CliContext c) => string.Equals(Option(c.Args, "--confirm"), c.Username, StringComparison.Ordinal);

    private static int Previewed(CliContext c, string arguments)
    {
        c.Output.WriteLine($"Preview only. Nothing was changed. To apply, repeat with --confirm {c.Username}:");
        c.Output.WriteLine($"  admin {arguments} --username {c.Username} --confirm {c.Username}");
        return 0;
    }

    private static int NotFound(CliContext c)
    {
        c.Output.WriteLine($"No account named '{c.Username}'.");
        return 2;
    }

    private static int Usage1(TextWriter output)
    {
        output.WriteLine(Usage);
        return 1;
    }

    private static async Task<bool> ExistsAsync(CliContext c, CancellationToken ct)
    {
        if (await c.Db.StaffAccounts.AnyAsync(a => a.Username == c.Username, ct))
        {
            return true;
        }

        NotFound(c);
        return false;
    }

    /// <summary>The target account, locked FOR UPDATE until commit (serializes against sign-in and in-flight access checks).</summary>
    private static Task<StaffAccount?> LockAccountAsync(CliContext c, CancellationToken ct) =>
        c.Db.StaffAccounts.FromSql($"SELECT * FROM identity_access.staff_accounts WHERE username = {c.Username} FOR UPDATE").SingleOrDefaultAsync(ct);

    /// <summary>Transaction-wide serialization of every change that can add or remove an accounts.manage holder.</summary>
    private static Task LockAccountsManageAsync(IdentityAccessDbContext db, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({IdentityAccessDbContext.AccountsManageLockKey}, 0))", ct);

    /// <summary>Active accounts whose active roles grant accounts.manage, optionally excluding one account.</summary>
    private static Task<int> CountAccountsManagersAsync(IdentityAccessDbContext db, Guid? except, CancellationToken ct)
    {
        var managerRoles = StaffRoles.All.Where(r => RolePermissions.For(r).Contains(StaffPermissions.AccountsManage)).ToList();
        return db.StaffRoleAssignments
            .Where(r => r.RevokedAtUtc == null && managerRoles.Contains(r.Role) && (except == null || r.StaffAccountId != except))
            .Join(db.StaffAccounts.Where(a => a.IsActive), r => r.StaffAccountId, a => a.Id, (r, a) => a.Id)
            .Distinct()
            .CountAsync(ct);
    }

    /// <summary>True when <paramref name="accountId"/> is an active accounts.manage holder and no other active holder exists.</summary>
    private static async Task<bool> IsLastAccountsManagerAsync(IdentityAccessDbContext db, Guid accountId, CancellationToken ct)
    {
        var total = await CountAccountsManagersAsync(db, null, ct);
        var others = await CountAccountsManagersAsync(db, accountId, ct);
        return total > others && others == 0;
    }

    /// <summary>Access changed: rotate the stamp and revoke every session in the same transaction.</summary>
    private static async Task EndSessionsAsync(CliContext c, StaffAccount account, string reason, CancellationToken ct)
    {
        account.RotateSecurityStamp(c.Now);
        await RevokeAllAsync(c.Db, account.Id, reason, c.Now, ct);
    }

    private static AccessAuditRecord HostAudit(string permission, string action, Guid target, string command, string? detail, DateTime now) =>
        new(AccessAuditRecord.HostOperatorActor,
            new AccessAuditEntry(null, null, permission, action, AccessAuditResources.StaffAccount, target, AccessAuditOutcomes.Allowed, CliRoute + command, detail),
            now);

    private static string? ReadNewPassword(ISecretReader secrets, string username, TextWriter output)
    {
        var password = secrets.ReadSecret("New password (input hidden): ");
        if (password is null)
        {
            output.WriteLine("No password was entered.");
            return null;
        }

        if (PasswordPolicy.Check(password, username) is { } problem)
        {
            output.WriteLine($"Password rejected: {problem}");
            return null;
        }

        if (!string.Equals(secrets.ReadSecret("Repeat the password: "), password, StringComparison.Ordinal))
        {
            output.WriteLine("The two passwords do not match. Nothing was changed.");
            return null;
        }

        return password;
    }

    private static async Task RevokeAllAsync(IdentityAccessDbContext db, Guid accountId, string reason, DateTime now, CancellationToken cancellationToken)
    {
        foreach (var session in await db.StaffSessions.Where(s => s.StaffAccountId == accountId && s.RevokedAtUtc == null).ToListAsync(cancellationToken))
        {
            session.Revoke(reason, now);
        }
    }

    private static string? Option(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static List<string> Options(string[] args, string name)
    {
        var values = new List<string>();
        for (var i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == name)
            {
                values.Add(args[i + 1]);
            }
        }

        return values;
    }

    private const string Usage =
        "Usage: admin <command> --username <name> [options]\n" +
        "  provision --display-name \"<name>\" [--role clinic_admin|receptionist|doctor ...]   (no --role: clinic_admin)\n" +
        "  reset-password | disable | enable | revoke-sessions | show-access\n" +
        "  grant-role --role <role> [--confirm <username>]     roles: clinic_admin, owner, receptionist, doctor\n" +
        "  revoke-role --role <role> [--confirm <username>]\n" +
        "  link-doctor --doctor <doctor id> [--confirm <username>]\n" +
        "  unlink-doctor [--confirm <username>]\n" +
        "  bootstrap-owner [--confirm <username>]               (first owner only)\n" +
        "  Without --confirm, access changes only print a preview.\n" +
        "  username: 3-64 characters, lower-case letters, digits, '.', '_' or '-'.\n" +
        "  Passwords are prompted without echo (never pass them as arguments).";

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{2,63}$")]
    private static partial Regex UsernameFormat();
}
