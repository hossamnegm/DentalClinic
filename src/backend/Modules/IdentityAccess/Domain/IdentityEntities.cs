using DentalClinic.Modules.IdentityAccess.Contracts;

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

    /// <summary>
    /// LEGACY column (DEC-018), kept only so the pre-EDHR schema stays intact; always <c>clinic_admin</c>. It is NOT
    /// authoritative: access comes from the active <see cref="StaffRoleAssignment"/> rows (EDHR-002A, DEC-030).
    /// </summary>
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

/// <summary>
/// The fixed role → permission map (EDHR-002A, OD-AUTH-01/02/07, owner-approved in Issue #39). Explicit grants only:
/// the effective permissions of an account are the UNION of its active roles' lists. No wildcard, no inheritance.
/// </summary>
internal static class RolePermissions
{
    private static readonly Dictionary<string, string[]> Map = new(StringComparer.Ordinal)
    {
        [StaffRoles.ClinicAdmin] =
        [
            StaffPermissions.AppointmentsRead, StaffPermissions.AppointmentsManage, StaffPermissions.AppointmentsProgress,
            StaffPermissions.CalendarBlocksManage, StaffPermissions.ClinicConfigure, StaffPermissions.BookingConfigure,
            StaffPermissions.ReportsRead, StaffPermissions.PatientsRead, StaffPermissions.PatientsChannelManage,
            StaffPermissions.PatientsIdentityVerify, StaffPermissions.AppointmentsSubjectAssign,
            StaffPermissions.PatientsWrite, StaffPermissions.PatientsArchive,
            // OD-VER-01 (DEC-034): in-person patient confirmation is doctor and clinic_admin only.
            StaffPermissions.PatientsIdentityAttest,
        ],
        // OD-AUTH-05: the owner alone has no patient data, archive or merge access.
        [StaffRoles.Owner] =
        [
            StaffPermissions.ClinicConfigure, StaffPermissions.BookingConfigure, StaffPermissions.ReportsRead,
            StaffPermissions.AccountsManage, StaffPermissions.AuditRead,
        ],
        [StaffRoles.Receptionist] =
        [
            StaffPermissions.AppointmentsRead, StaffPermissions.AppointmentsManage, StaffPermissions.AppointmentsProgress,
            StaffPermissions.PatientsRead, StaffPermissions.PatientsChannelManage, StaffPermissions.PatientsIdentityVerify,
            StaffPermissions.AppointmentsSubjectAssign, StaffPermissions.PatientsWrite,
        ],
        // calendar.blocks.manage for a doctor is scoped to the own ACTIVE linked doctor (enforced by Booking).
        // OD-AUTH-05: merge and its reversal are doctor-only.
        [StaffRoles.Doctor] =
        [
            StaffPermissions.AppointmentsRead, StaffPermissions.AppointmentsProgress, StaffPermissions.CalendarBlocksManage,
            StaffPermissions.PatientsRead, StaffPermissions.PatientsChannelManage, StaffPermissions.PatientsIdentityVerify,
            StaffPermissions.AppointmentsSubjectAssign, StaffPermissions.PatientsWrite, StaffPermissions.PatientsArchive,
            StaffPermissions.PatientsMerge, StaffPermissions.PatientsIdentityAttest,
        ],
    };

    public static IReadOnlyList<string> For(string role) => Map.TryGetValue(role, out var permissions) ? permissions : [];

    /// <summary>Sorted, de-duplicated union. Unknown role names grant nothing.</summary>
    public static IReadOnlyList<string> Union(IEnumerable<string> roles) =>
        [.. roles.Where(StaffRoles.IsKnown).SelectMany(For).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
}

/// <summary>
/// One role held by one account (EDHR-002A M1). Granting inserts a row; revoking stamps <see cref="RevokedAtUtc"/> (the
/// row stays as history). The database allows at most one ACTIVE row per (account, role).
/// </summary>
internal sealed class StaffRoleAssignment
{
    public const string ByMigration = "migration";
    public const string ByHostOperator = "host_operator";

    private StaffRoleAssignment()
    {
    }

    public StaffRoleAssignment(Guid staffAccountId, string role, string grantedBy, DateTime nowUtc)
    {
        Id = Guid.CreateVersion7();
        StaffAccountId = staffAccountId;
        Role = role;
        GrantedBy = grantedBy;
        GrantedAtUtc = nowUtc;
    }

    public Guid Id { get; private set; }

    public Guid StaffAccountId { get; private set; }

    public string Role { get; private set; } = string.Empty;

    public DateTime GrantedAtUtc { get; private set; }

    public string GrantedBy { get; private set; } = string.Empty;

    public DateTime? RevokedAtUtc { get; private set; }

    public string? RevokedBy { get; private set; }

    public void Revoke(string by, DateTime nowUtc)
    {
        RevokedAtUtc ??= nowUtc;
        RevokedBy ??= by;
    }
}

/// <summary>
/// Link between a staff account and a Clinic doctor id (EDHR-002A M1, FR-AUTH-02). At most one ACTIVE link per account
/// and per doctor (partial unique indexes). Unlinking stamps <see cref="UnlinkedAtUtc"/>; rows are kept as history. No
/// cross-schema foreign key: the doctor is validated through the Clinic contract.
/// </summary>
internal sealed class StaffDoctorLink
{
    private StaffDoctorLink()
    {
    }

    public StaffDoctorLink(Guid staffAccountId, Guid doctorId, DateTime nowUtc)
    {
        Id = Guid.CreateVersion7();
        StaffAccountId = staffAccountId;
        DoctorId = doctorId;
        LinkedAtUtc = nowUtc;
    }

    public Guid Id { get; private set; }

    public Guid StaffAccountId { get; private set; }

    public Guid DoctorId { get; private set; }

    public DateTime LinkedAtUtc { get; private set; }

    public DateTime? UnlinkedAtUtc { get; private set; }

    public void Unlink(DateTime nowUtc) => UnlinkedAtUtc ??= nowUtc;
}

/// <summary>
/// Append-only access audit row (EDHR-002A M1, FR-AUTH-04). Ids and codes only (see <see cref="AccessAuditEntry"/>).
/// UPDATE and DELETE are refused by a database trigger. <c>actor_kind</c> is <c>staff</c> (HTTP, with the account and
/// session) or <c>host_operator</c> (the owner-run offline CLI: no staff session exists, and none is invented).
/// </summary>
internal sealed class AccessAuditRecord
{
    public const string StaffActor = "staff";
    public const string HostOperatorActor = "host_operator";

    private AccessAuditRecord()
    {
    }

    public AccessAuditRecord(string actorKind, AccessAuditEntry entry, DateTime nowUtc)
    {
        Id = Guid.CreateVersion7();
        OccurredAtUtc = nowUtc;
        ActorKind = actorKind;
        StaffAccountId = entry.StaffAccountId;
        SessionId = entry.SessionId;
        Permission = entry.Permission;
        Action = entry.Action;
        ResourceType = entry.ResourceType;
        ResourceId = entry.ResourceId;
        Outcome = entry.Outcome;
        Route = entry.Route;
        Detail = entry.Detail;
    }

    public Guid Id { get; private set; }

    public DateTime OccurredAtUtc { get; private set; }

    public string ActorKind { get; private set; } = string.Empty;

    public Guid? StaffAccountId { get; private set; }

    public Guid? SessionId { get; private set; }

    public string? Permission { get; private set; }

    public string Action { get; private set; } = string.Empty;

    public string? ResourceType { get; private set; }

    public Guid? ResourceId { get; private set; }

    public string Outcome { get; private set; } = string.Empty;

    public string? Route { get; private set; }

    public string? Detail { get; private set; }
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

    // EDHR-002A (M1 StaffPermissions).
    public const string RoleGranted = "role_granted";
    public const string RoleRevoked = "role_revoked";
    public const string DoctorLinked = "doctor_linked";
    public const string DoctorUnlinked = "doctor_unlinked";
    public const string OwnerBootstrapped = "owner_bootstrapped";
    public const string LoginRejectedNoRole = "login_rejected_no_role";

    public static readonly string[] All =
    [
        AccountProvisioned, PasswordReset, AccountDisabled, AccountEnabled, SessionsRevoked, LoginSucceeded,
        LoginFailedUnknownUser, LoginFailedBadPassword, LoginLockedOut, LoginRejectedLocked, LoginRejectedDisabled,
        Logout, SessionRejected, RoleGranted, RoleRevoked, DoctorLinked, DoctorUnlinked, OwnerBootstrapped, LoginRejectedNoRole,
    ];

    /// <summary>The event types that existed before EDHR-002A (the migration's Down refuses while newer ones exist).</summary>
    public static readonly string[] Legacy =
    [
        AccountProvisioned, PasswordReset, AccountDisabled, AccountEnabled, SessionsRevoked, LoginSucceeded,
        LoginFailedUnknownUser, LoginFailedBadPassword, LoginLockedOut, LoginRejectedLocked, LoginRejectedDisabled,
        Logout, SessionRejected,
    ];
}
