using System.Text;
using System.Text.RegularExpressions;
using DentalClinic.Modules.IdentityAccess.Auth;
using DentalClinic.Modules.IdentityAccess.Domain;
using DentalClinic.Modules.IdentityAccess.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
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
/// Owner-run, offline admin account commands. Invoked as <c>dotnet run --project src/backend/DentalClinic.Api -- admin &lt;command&gt;</c>:
/// the host recognises the <c>admin</c> argument, runs the command against the configured database and exits WITHOUT
/// starting the web server. There is no HTTP endpoint for any of this, no default account and no seed.
/// <list type="bullet">
/// <item><c>admin provision --username U --display-name "N"</c>: creates the account (role <c>clinic_admin</c>); refuses if it exists.</item>
/// <item><c>admin reset-password --username U</c>: new password; revokes every session.</item>
/// <item><c>admin disable --username U</c> / <c>admin enable --username U</c>: disable revokes every session immediately.</item>
/// <item><c>admin revoke-sessions --username U</c>: signs the account out everywhere.</item>
/// </list>
/// Passwords are read without echo (or one line per prompt from redirected stdin), checked against
/// <see cref="PasswordPolicy"/>, confirmed, hashed and never printed or logged.
/// </summary>
public static partial class AdminCli
{
    public const string CommandName = "admin";

    public static bool IsAdminCommand(string[] args) => args.Length > 0 && args[0] == CommandName;

    /// <summary>Exit codes: 0 success, 1 usage error, 2 refused (exists / not found / weak password / mismatch).</summary>
    public static async Task<int> RunAsync(string[] args, IServiceProvider services, ISecretReader secrets, TextWriter output, CancellationToken cancellationToken)
    {
        var command = args.Length > 1 ? args[1] : string.Empty;
        var username = Option(args, "--username");
        if (username is null || !UsernameFormat().IsMatch(AdminSignInService.Normalize(username)))
        {
            output.WriteLine(Usage);
            return 1;
        }

        username = AdminSignInService.Normalize(username);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<StaffAccount>>();
        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;

        switch (command)
        {
            case "provision":
            {
                var displayName = Option(args, "--display-name")?.Trim();
                if (string.IsNullOrEmpty(displayName) || displayName.Length > StaffAccount.DisplayNameMaxLength)
                {
                    output.WriteLine("--display-name is required (1-100 characters).");
                    return 1;
                }

                if (await db.StaffAccounts.AnyAsync(a => a.Username == username, cancellationToken))
                {
                    output.WriteLine($"Account '{username}' already exists. Nothing was changed. Use 'reset-password' to change its password.");
                    return 2;
                }

                if (ReadNewPassword(secrets, username, output) is not { } password)
                {
                    return 2;
                }

                var account = new StaffAccount(Guid.CreateVersion7(), username, displayName, StaffRoles.ClinicAdmin, now);
                account.SetPasswordHash(hasher.HashPassword(account, password), now);
                db.StaffAccounts.Add(account);
                db.SecurityAuditEvents.Add(new SecurityAuditEvent(AuditEvents.AccountProvisioned, account.Id, null, now));
                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
                {
                    output.WriteLine($"Account '{username}' was created concurrently by another command. Nothing was changed.");
                    return 2;
                }

                output.WriteLine($"Created admin account '{username}' (role {StaffRoles.ClinicAdmin}).");
                return 0;
            }

            case "reset-password":
            {
                if (await FindAsync(db, username, output, cancellationToken) is not { } account
                    || ReadNewPassword(secrets, username, output) is not { } password)
                {
                    return 2;
                }

                account.SetPasswordHash(hasher.HashPassword(account, password), now);
                await RevokeAllAsync(db, account.Id, "password_reset", now, cancellationToken);
                db.SecurityAuditEvents.Add(new SecurityAuditEvent(AuditEvents.PasswordReset, account.Id, null, now));
                await db.SaveChangesAsync(cancellationToken);
                output.WriteLine($"Password changed for '{username}'. All of its sessions were signed out.");
                return 0;
            }

            case "disable":
            case "enable":
            {
                if (await FindAsync(db, username, output, cancellationToken) is not { } account)
                {
                    return 2;
                }

                var enable = command == "enable";
                account.SetActive(enable, now);
                if (!enable)
                {
                    await RevokeAllAsync(db, account.Id, "account_disabled", now, cancellationToken);
                }

                db.SecurityAuditEvents.Add(new SecurityAuditEvent(enable ? AuditEvents.AccountEnabled : AuditEvents.AccountDisabled, account.Id, null, now));
                await db.SaveChangesAsync(cancellationToken);
                output.WriteLine(enable ? $"Account '{username}' enabled." : $"Account '{username}' disabled and signed out everywhere.");
                return 0;
            }

            case "revoke-sessions":
            {
                if (await FindAsync(db, username, output, cancellationToken) is not { } account)
                {
                    return 2;
                }

                account.RotateSecurityStamp(now);
                await RevokeAllAsync(db, account.Id, "revoked_by_owner", now, cancellationToken);
                db.SecurityAuditEvents.Add(new SecurityAuditEvent(AuditEvents.SessionsRevoked, account.Id, null, now));
                await db.SaveChangesAsync(cancellationToken);
                output.WriteLine($"All sessions of '{username}' were signed out.");
                return 0;
            }

            default:
                output.WriteLine(Usage);
                return 1;
        }
    }

    /// <summary>
    /// The id of the ACTIVE <c>clinic_admin</c> account with this username, or null. The host uses it to attribute other
    /// modules' owner-run commands (MVP-013 clinic provisioning) to a real staff account in their audit trail.
    /// </summary>
    public static async Task<Guid?> FindActiveAdminIdAsync(IServiceProvider services, string username, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(username);
        var normalized = AdminSignInService.Normalize(username);
        if (!UsernameFormat().IsMatch(normalized))
        {
            return null;
        }

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var account = await db.StaffAccounts.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Username == normalized && a.IsActive && a.Role == StaffRoles.ClinicAdmin, cancellationToken);
        return account?.Id;
    }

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

    private static async Task<StaffAccount?> FindAsync(IdentityAccessDbContext db, string username, TextWriter output, CancellationToken cancellationToken)
    {
        var account = await db.StaffAccounts.SingleOrDefaultAsync(a => a.Username == username, cancellationToken);
        if (account is null)
        {
            output.WriteLine($"No account named '{username}'.");
        }

        return account;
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

    private const string Usage =
        "Usage: admin <provision|reset-password|disable|enable|revoke-sessions> --username <name> [--display-name \"<name>\"]\n" +
        "  username: 3-64 characters, lower-case letters, digits, '.', '_' or '-'.\n" +
        "  Passwords are prompted without echo (never pass them as arguments).";

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{2,63}$")]
    private static partial Regex UsernameFormat();
}
