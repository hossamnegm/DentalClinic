namespace DentalClinic.Modules.IdentityAccess.Auth;

/// <summary>
/// Configuration section <c>IdentityAccess:AdminAuth</c>. Technical security settings with conservative defaults.
/// They are provisional (DEC-018): session length, lockout and password rules should be confirmed by the owner.
/// </summary>
public sealed class AdminAuthOptions
{
    public const string SectionName = "IdentityAccess:AdminAuth";

    /// <summary>A session ends after this much inactivity (5–240 minutes).</summary>
    public int IdleTimeoutMinutes { get; set; } = 30;

    /// <summary>A session ends this long after sign-in, whatever the activity (1–24 hours).</summary>
    public int AbsoluteLifetimeHours { get; set; } = 8;

    /// <summary>Wrong passwords before the account is locked (3–20).</summary>
    public int MaxFailedAttempts { get; set; } = 5;

    /// <summary>Lockout length (1–1440 minutes).</summary>
    public int LockoutMinutes { get; set; } = 15;

    /// <summary>Login requests per client IP per minute (1–120).</summary>
    public int LoginRequestsPerMinutePerClient { get; set; } = 10;

    /// <summary>PBKDF2-HMAC-SHA512 iterations for new hashes (OWASP 2023: at least 210,000).</summary>
    public int PasswordHashIterations { get; set; } = 210_000;

    internal IEnumerable<string> Validate()
    {
        if (IdleTimeoutMinutes is < 5 or > 240) yield return $"{SectionName}:IdleTimeoutMinutes must be 5-240.";
        if (AbsoluteLifetimeHours is < 1 or > 24) yield return $"{SectionName}:AbsoluteLifetimeHours must be 1-24.";
        if (MaxFailedAttempts is < 3 or > 20) yield return $"{SectionName}:MaxFailedAttempts must be 3-20.";
        if (LockoutMinutes is < 1 or > 1440) yield return $"{SectionName}:LockoutMinutes must be 1-1440.";
        if (LoginRequestsPerMinutePerClient is < 1 or > 120) yield return $"{SectionName}:LoginRequestsPerMinutePerClient must be 1-120.";
        if (PasswordHashIterations is < 210_000 or > 2_000_000) yield return $"{SectionName}:PasswordHashIterations must be 210000-2000000.";
    }
}

/// <summary>Strong-password rule for owner-provisioned staff passwords (provisional, DEC-018).</summary>
internal static class PasswordPolicy
{
    public const int MinLength = 14;
    public const int MaxLength = 128;

    /// <summary>A few frequent choices to refuse outright (the length rule already rejects most common passwords).</summary>
    private static readonly string[] Forbidden = ["password", "dentalclinic", "clinic", "admin", "qwerty", "123456", "000000"];

    /// <summary>Returns null when acceptable, otherwise a reason. Never echoes the password.</summary>
    public static string? Check(string password, string username)
    {
        if (password.Length < MinLength || password.Length > MaxLength)
        {
            return $"The password must be {MinLength}-{MaxLength} characters long.";
        }

        if (password.Distinct().Count() < 6)
        {
            return "The password must contain at least 6 different characters.";
        }

        var lower = password.ToLowerInvariant();
        if (username.Length >= 3 && lower.Contains(username, StringComparison.Ordinal))
        {
            return "The password must not contain the username.";
        }

        return Forbidden.Any(word => lower.Contains(word, StringComparison.Ordinal))
            ? "The password must not contain common words such as 'password', 'admin' or the clinic name."
            : null;
    }
}
