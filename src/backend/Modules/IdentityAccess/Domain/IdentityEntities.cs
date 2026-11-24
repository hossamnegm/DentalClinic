namespace DentalClinic.Modules.IdentityAccess.Domain;

/// <summary>
/// A clinic staff member who can sign in to the admin portal. Created only by the owner-run provisioning command
/// (never by an endpoint, seed or default). The password is stored only as an ASP.NET Core Identity
/// <c>PasswordHasher</c> hash (PBKDF2-HMAC-SHA512).
/// </summary>
internal sealed class StaffAccount
{
    public const int UsernameMaxLength = 64;
    public const int DisplayNameMaxLength = 100;

    private StaffAccount()
    {
    }

    public StaffAccount(Guid id, string username, string displayName, string role, DateTime nowUtc)
    {
        Id = id;
        Username = username;
        DisplayName = displayName;
        Role = role;
        IsActive = true;
        SecurityStamp = NewStamp();
        CreatedAtUtc = nowUtc;
        UpdatedAtUtc = nowUtc;
    }

    public Guid Id { get; private set; }

    /// <summary>Normalized (trimmed, lower-case invariant) and unique.</summary>
    public string Username { get; private set; } = string.Empty;

    public string DisplayName { get; private set; } = string.Empty;

    public string PasswordHash { get; private set; } = string.Empty;

    /// <summary>Only <see cref="StaffRoles.ClinicAdmin"/> exists (provisional technical minimum, DEC-018).</summary>
    public string Role { get; private set; } = string.Empty;

    public bool IsActive { get; private set; }

    /// <summary>Changes on password reset, disable and session revocation; a session whose stamp differs is invalid.</summary>
    public string SecurityStamp { get; private set; } = string.Empty;

    public int FailedLoginCount { get; private set; }

    public DateTime? LockoutEndUtc { get; private set; }

    public DateTime? LastLoginAtUtc { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }

    public DateTime UpdatedAtUtc { get; private set; }

    public bool IsLockedOut(DateTime nowUtc) => LockoutEndUtc is { } end && end > nowUtc;

    public void SetPasswordHash(string hash, DateTime nowUtc)
    {
        PasswordHash = hash;
        SecurityStamp = NewStamp();
        FailedLoginCount = 0;
        LockoutEndUtc = null;
        UpdatedAtUtc = nowUtc;
    }

    /// <summary>Stores a stronger hash of the SAME password (iteration upgrade). The security stamp is unchanged.</summary>
    public void UpgradePasswordHash(string hash, DateTime nowUtc)
    {
        PasswordHash = hash;
        UpdatedAtUtc = nowUtc;
    }

    /// <summary>Counts a failed password; locks the account when the threshold is reached. Returns true when it locked.</summary>
    public bool RegisterFailedLogin(int maxFailedAttempts, TimeSpan lockoutDuration, DateTime nowUtc)
    {
        FailedLoginCount++;
        UpdatedAtUtc = nowUtc;
        if (FailedLoginCount < maxFailedAttempts)
        {
            return false;
        }

        LockoutEndUtc = nowUtc + lockoutDuration;
        FailedLoginCount = 0;
        return true;
    }

    public void RegisterSuccessfulLogin(DateTime nowUtc)
    {
        FailedLoginCount = 0;
        LockoutEndUtc = null;
        LastLoginAtUtc = nowUtc;
        UpdatedAtUtc = nowUtc;
    }

    public void SetActive(bool active, DateTime nowUtc)
    {
        IsActive = active;
        SecurityStamp = NewStamp();
        UpdatedAtUtc = nowUtc;
    }

    public void RotateSecurityStamp(DateTime nowUtc)
    {
        SecurityStamp = NewStamp();
        UpdatedAtUtc = nowUtc;
    }

    private static string NewStamp() => Guid.NewGuid().ToString("N");
}

internal static class StaffRoles
{
    /// <summary>The single provisional role: full read access to the admin portal. Staff role policy needs owner input.</summary>
    public const string ClinicAdmin = "clinic_admin";
}

/// <summary>
/// A server-side admin session. The browser cookie (encrypted by ASP.NET Core Data Protection) carries the session id;
/// the database stores only its SHA-256. Every request re-validates it, so logout, revocation and account disable take
/// effect immediately rather than at cookie expiry.
/// </summary>
internal sealed class StaffSession
{
    private StaffSession()
    {
    }

    public StaffSession(Guid id, Guid staffAccountId, byte[] tokenHash, string securityStamp, DateTime nowUtc, DateTime idleExpiresAtUtc, DateTime absoluteExpiresAtUtc)
    {
        Id = id;
        StaffAccountId = staffAccountId;
        TokenHash = tokenHash;
        SecurityStamp = securityStamp;
        CreatedAtUtc = nowUtc;
        LastSeenAtUtc = nowUtc;
        IdleExpiresAtUtc = idleExpiresAtUtc;
        AbsoluteExpiresAtUtc = absoluteExpiresAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid StaffAccountId { get; private set; }

    public byte[] TokenHash { get; private set; } = [];

    /// <summary>The account's security stamp when the session started.</summary>
    public string SecurityStamp { get; private set; } = string.Empty;

    public DateTime CreatedAtUtc { get; private set; }

    public DateTime LastSeenAtUtc { get; private set; }

    public DateTime IdleExpiresAtUtc { get; private set; }

    public DateTime AbsoluteExpiresAtUtc { get; private set; }

    public DateTime? RevokedAtUtc { get; private set; }

    public string? RevokedReason { get; private set; }

    public bool IsUsable(DateTime nowUtc) => RevokedAtUtc is null && IdleExpiresAtUtc > nowUtc && AbsoluteExpiresAtUtc > nowUtc;

    public void Touch(DateTime nowUtc, TimeSpan idleTimeout)
    {
        LastSeenAtUtc = nowUtc;
        var idle = nowUtc + idleTimeout;
        IdleExpiresAtUtc = idle < AbsoluteExpiresAtUtc ? idle : AbsoluteExpiresAtUtc;
    }

    public void Revoke(string reason, DateTime nowUtc)
    {
        RevokedAtUtc ??= nowUtc;
        RevokedReason ??= reason;
    }
}

/// <summary>
/// Append-only security audit trail. Never contains passwords, session tokens, cookies or patient data. Failed logins
/// for unknown usernames carry no account id and no username (only that an attempt happened).
/// </summary>
internal sealed class SecurityAuditEvent
{
    private SecurityAuditEvent()
    {
    }

    public SecurityAuditEvent(string eventType, Guid? staffAccountId, Guid? sessionId, DateTime occurredAtUtc)
    {
        Id = Guid.CreateVersion7();
        EventType = eventType;
        StaffAccountId = staffAccountId;
        SessionId = sessionId;
        OccurredAtUtc = occurredAtUtc;
    }

    public Guid Id { get; private set; }

    public string EventType { get; private set; } = string.Empty;

    public Guid? StaffAccountId { get; private set; }

    public Guid? SessionId { get; private set; }

    public DateTime OccurredAtUtc { get; private set; }
}

internal static class AuditEvents
{
    public const string AccountProvisioned = "account_provisioned";
    public const string PasswordReset = "password_reset";
    public const string AccountDisabled = "account_disabled";
    public const string AccountEnabled = "account_enabled";
    public const string SessionsRevoked = "sessions_revoked";
    public const string LoginSucceeded = "login_succeeded";
    public const string LoginFailedUnknownUser = "login_failed_unknown_user";
    public const string LoginFailedBadPassword = "login_failed_bad_password";
    public const string LoginLockedOut = "login_locked_out";
    public const string LoginRejectedLocked = "login_rejected_locked";
    public const string LoginRejectedDisabled = "login_rejected_disabled";
    public const string Logout = "logout";
    public const string SessionRejected = "session_rejected";

    public static readonly string[] All =
    [
        AccountProvisioned, PasswordReset, AccountDisabled, AccountEnabled, SessionsRevoked, LoginSucceeded,
        LoginFailedUnknownUser, LoginFailedBadPassword, LoginLockedOut, LoginRejectedLocked, LoginRejectedDisabled,
        Logout, SessionRejected,
    ];
}
