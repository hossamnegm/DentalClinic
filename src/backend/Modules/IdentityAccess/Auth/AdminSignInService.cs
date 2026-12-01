using System.Security.Claims;
using System.Security.Cryptography;
using DentalClinic.Modules.IdentityAccess.Domain;
using DentalClinic.Modules.IdentityAccess.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DentalClinic.Modules.IdentityAccess.Auth;

internal abstract record SignInResult
{
    public sealed record Succeeded(ClaimsPrincipal Principal, StaffAccount Account, DateTime SessionExpiresAtUtc, Contracts.StaffAccessSnapshot Access) : SignInResult;

    /// <summary>Wrong username, wrong password, locked or disabled: deliberately indistinguishable to the caller.</summary>
    public sealed record Failed : SignInResult;
}

/// <summary>Claim types placed in the encrypted admin cookie.</summary>
internal static class AdminClaims
{
    public const string SessionToken = "dc:sid";
    public const string SecurityStamp = "dc:stamp";
}

/// <summary>
/// Password sign-in, server-side sessions and revocation.
/// <list type="bullet">
/// <item>The account row is locked (<c>FOR UPDATE</c>) for the whole attempt, so parallel attempts are serialized and
///   can never test more passwords than the lockout threshold allows.</item>
/// <item>Unknown usernames run a dummy hash verification (similar timing) and every failure looks the same.</item>
/// <item>Passwords use ASP.NET Core Identity <see cref="PasswordHasher{TUser}"/> (PBKDF2-HMAC-SHA512, iterations from
///   <see cref="AdminAuthOptions.PasswordHashIterations"/>); weaker stored hashes are upgraded on success.</item>
/// <item>A session is a random 256-bit token kept in the encrypted cookie; the database stores its SHA-256.</item>
/// <item>No password, token or cookie is ever logged or audited.</item>
/// </list>
/// </summary>
internal sealed partial class AdminSignInService(
    IdentityAccessDbContext db,
    IPasswordHasher<StaffAccount> hasher,
    IOptions<AdminAuthOptions> options,
    TimeProvider clock,
    ILogger<AdminSignInService> logger)
{
    /// <summary>Hash of a random value, used to spend comparable time when the username does not exist.</summary>
    private static readonly Lazy<string> DummyHash = new(() =>
        new PasswordHasher<StaffAccount>(Options.Create(new PasswordHasherOptions { IterationCount = 210_000 }))
            .HashPassword(null!, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));

    public static string Normalize(string username) => username.Trim().ToLowerInvariant();

    public async Task<SignInResult> SignInAsync(string username, string password, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var normalized = Normalize(username);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var account = await db.StaffAccounts
            .FromSql($"SELECT * FROM identity_access.staff_accounts WHERE username = {normalized} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        var now = clock.GetUtcNow().UtcDateTime;

        if (account is null)
        {
            hasher.VerifyHashedPassword(null!, DummyHash.Value, password);
            await AuditAsync(AuditEvents.LoginFailedUnknownUser, null, null, now, transaction, cancellationToken);
            return new SignInResult.Failed();
        }

        if (!account.IsActive)
        {
            hasher.VerifyHashedPassword(account, DummyHash.Value, password);
            await AuditAsync(AuditEvents.LoginRejectedDisabled, account.Id, null, now, transaction, cancellationToken);
            return new SignInResult.Failed();
        }

        if (account.IsLockedOut(now))
        {
            hasher.VerifyHashedPassword(account, DummyHash.Value, password);
            await AuditAsync(AuditEvents.LoginRejectedLocked, account.Id, null, now, transaction, cancellationToken);
            return new SignInResult.Failed();
        }

        // EDHR-002A default-deny: an account without an active known role can sign in to nothing. Same answer and
        // similar timing as every other failure (no enumeration); the failed-attempt counter is not touched.
        var (roles, linkedDoctorId) = await Access.StaffAccessLoader.LoadAsync(db, account.Id, cancellationToken);
        if (Access.StaffAccessLoader.Snapshot(account.Id, Guid.Empty, roles, linkedDoctorId) is null)
        {
            hasher.VerifyHashedPassword(account, DummyHash.Value, password);
            await AuditAsync(AuditEvents.LoginRejectedNoRole, account.Id, null, now, transaction, cancellationToken);
            return new SignInResult.Failed();
        }

        var verification = account.PasswordHash.Length == 0
            ? PasswordVerificationResult.Failed
            : hasher.VerifyHashedPassword(account, account.PasswordHash, password);
        if (verification == PasswordVerificationResult.Failed)
        {
            var locked = account.RegisterFailedLogin(settings.MaxFailedAttempts, TimeSpan.FromMinutes(settings.LockoutMinutes), now);
            await AuditAsync(locked ? AuditEvents.LoginLockedOut : AuditEvents.LoginFailedBadPassword, account.Id, null, now, transaction, cancellationToken);
            return new SignInResult.Failed();
        }

        if (verification == PasswordVerificationResult.SuccessRehashNeeded)
        {
            account.UpgradePasswordHash(hasher.HashPassword(account, password), now); // same password: sessions stay valid
        }

        account.RegisterSuccessfulLogin(now);
        var token = RandomNumberGenerator.GetBytes(32);
        var absolute = now.AddHours(settings.AbsoluteLifetimeHours);
        var idle = now.AddMinutes(settings.IdleTimeoutMinutes);
        var session = new StaffSession(Guid.CreateVersion7(), account.Id, SHA256.HashData(token), account.SecurityStamp, now, idle < absolute ? idle : absolute, absolute);
        db.StaffSessions.Add(session);
        await AuditAsync(AuditEvents.LoginSucceeded, account.Id, session.Id, now, transaction, cancellationToken);

        LogSignedIn(logger, account.Id, session.Id);
        // No role or permission claim (EDHR-002A): authorization reads the CURRENT database roles on every request.
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, account.Id.ToString()),
                new Claim(ClaimTypes.Name, account.Username),
                new Claim(AdminClaims.SessionToken, Convert.ToBase64String(token)),
                new Claim(AdminClaims.SecurityStamp, account.SecurityStamp),
            ],
            AdminAuthentication.Scheme);
        return new SignInResult.Succeeded(
            new ClaimsPrincipal(identity), account, absolute, Access.StaffAccessLoader.Snapshot(account.Id, session.Id, roles, linkedDoctorId)!);
    }

    /// <summary>
    /// Revokes the session behind <paramref name="principal"/> (logout), with its audit row, in ONE transaction that first
    /// locks the account row <c>FOR UPDATE</c> — the account-first protocol of every other access change. A staff write
    /// already holding that row (<c>IStaffAccessGuard</c>) commits before logout returns; one that asks later is refused.
    /// A repeated or concurrent logout changes and audits nothing.
    /// </summary>
    public async Task RevokeAsync(ClaimsPrincipal principal, string reason, CancellationToken cancellationToken)
    {
        if (TokenHash(principal) is not { } hash)
        {
            return;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var session = await db.StaffSessions.AsNoTracking().Where(s => s.TokenHash == hash)
            .Select(s => new { s.Id, s.StaffAccountId })
            .SingleOrDefaultAsync(cancellationToken);
        if (session is null)
        {
            return;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"SELECT id FROM identity_access.staff_accounts WHERE id = {session.StaffAccountId} FOR UPDATE", cancellationToken);
        var revoked = await db.StaffSessions
            .Where(s => s.Id == session.Id && s.RevokedAtUtc == null)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.RevokedAtUtc, now).SetProperty(s => s.RevokedReason, reason), cancellationToken);
        if (revoked == 1)
        {
            db.SecurityAuditEvents.Add(new SecurityAuditEvent(AuditEvents.Logout, session.StaffAccountId, session.Id, now));
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    internal static byte[]? TokenHash(ClaimsPrincipal principal)
    {
        var value = principal.FindFirst(AdminClaims.SessionToken)?.Value;
        if (value is null)
        {
            return null;
        }

        try
        {
            var token = Convert.FromBase64String(value);
            return token.Length == 32 ? SHA256.HashData(token) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private async Task AuditAsync(
        string eventType, Guid? accountId, Guid? sessionId, DateTime now, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, CancellationToken cancellationToken)
    {
        db.SecurityAuditEvents.Add(new SecurityAuditEvent(eventType, accountId, sessionId, now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (eventType != AuditEvents.LoginSucceeded)
        {
            LogFailed(logger, eventType, accountId);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Admin {AccountId} signed in (session {SessionId}).")]
    private static partial void LogSignedIn(ILogger logger, Guid accountId, Guid sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Admin sign-in failed: {Reason} (account {AccountId}).")]
    private static partial void LogFailed(ILogger logger, string reason, Guid? accountId);
}
