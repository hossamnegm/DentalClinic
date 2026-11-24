using Microsoft.Extensions.Options;

namespace DentalClinic.Modules.Patients.Otp;

/// <summary>
/// Configuration section <c>Patients:Otp</c>. Every value is an <b>unapproved policy</b>, so none has a code
/// default. When any value is missing or out of bounds, OTP endpoints answer 503 <c>otp.unavailable</c> and no
/// code is sent or accepted (fail closed). <c>appsettings.Development.json</c> holds provisional local values.
/// </summary>
public sealed class OtpOptions
{
    public const string SectionName = "Patients:Otp";

    /// <summary>Codes are 6 random decimal digits (technical constant, not configurable).</summary>
    public const int CodeLength = 6;

    /// <summary>Minutes a code stays valid (1–30).</summary>
    public int? CodeLifetimeMinutes { get; set; }

    /// <summary>Wrong-code attempts per challenge before it is locked (1–10).</summary>
    public int? MaxAttempts { get; set; }

    /// <summary>Minimum seconds between two codes for the same phone (10–3600).</summary>
    public int? ResendCooldownSeconds { get; set; }

    /// <summary>Codes per phone per rolling hour (1–20).</summary>
    public int? MaxSendsPerPhonePerHour { get; set; }

    /// <summary>Minutes a verification proof can be used to book (1–60).</summary>
    public int? ProofLifetimeMinutes { get; set; }

    /// <summary>OTP requests per client IP per minute, both endpoints together (1–600).</summary>
    public int? RequestsPerMinutePerClient { get; set; }
}

internal sealed record OtpPolicy(
    TimeSpan CodeLifetime,
    int MaxAttempts,
    TimeSpan ResendCooldown,
    int MaxSendsPerPhonePerHour,
    TimeSpan ProofLifetime,
    int RequestsPerMinutePerClient,
    OtpKeyRing KeyRing);

/// <summary>
/// Policy values (<see cref="OtpOptions"/>) plus server-side keys (<see cref="OtpSecretOptions"/>). Both are required:
/// a missing or invalid key fails closed exactly like a missing policy value.
/// </summary>
internal sealed class OtpPolicyProvider(IOptionsMonitor<OtpOptions> options, IOptionsMonitor<OtpSecretOptions> secrets)
{
    public OtpPolicy? Current => Validate(options.CurrentValue, secrets.CurrentValue, out _);

    internal static OtpPolicy? Validate(OtpOptions value, OtpSecretOptions secretValue, out IReadOnlyList<string> errors)
    {
        var list = new List<string>();
        var keyRing = OtpKeyRing.Create(secretValue, list);
        var lifetime = Bounded(value.CodeLifetimeMinutes, nameof(OtpOptions.CodeLifetimeMinutes), 1, 30, list);
        var attempts = Bounded(value.MaxAttempts, nameof(OtpOptions.MaxAttempts), 1, 10, list);
        var cooldown = Bounded(value.ResendCooldownSeconds, nameof(OtpOptions.ResendCooldownSeconds), 10, 3600, list);
        var perHour = Bounded(value.MaxSendsPerPhonePerHour, nameof(OtpOptions.MaxSendsPerPhonePerHour), 1, 20, list);
        var proof = Bounded(value.ProofLifetimeMinutes, nameof(OtpOptions.ProofLifetimeMinutes), 1, 60, list);
        var perClient = Bounded(value.RequestsPerMinutePerClient, nameof(OtpOptions.RequestsPerMinutePerClient), 1, 600, list);
        errors = list;
        return list.Count > 0
            ? null
            : new OtpPolicy(
                TimeSpan.FromMinutes(lifetime), attempts, TimeSpan.FromSeconds(cooldown), perHour, TimeSpan.FromMinutes(proof), perClient, keyRing!);
    }

    private static int Bounded(int? value, string name, int min, int max, List<string> errors)
    {
        if (value is null || value < min || value > max)
        {
            errors.Add($"{OtpOptions.SectionName}:{name} must be set between {min} and {max}.");
            return 0;
        }

        return value.Value;
    }
}
