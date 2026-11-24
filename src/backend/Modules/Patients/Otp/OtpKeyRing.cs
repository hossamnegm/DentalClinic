using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DentalClinic.Modules.Patients.Otp;

/// <summary>
/// Configuration section <c>Patients:OtpSecrets</c>: the server-side HMAC keys that protect stored OTP codes.
/// </summary>
/// <remarks>
/// <para><b>Why:</b> an OTP has only 10^6 values. A plain or salted hash stored next to its salt can be brute-forced
/// offline in well under a second by anyone holding a database copy. With an HMAC keyed by a secret that lives
/// <b>outside PostgreSQL and outside Git</b>, a database-only attacker cannot test a single guess.</para>
/// <para><b>Where:</b> user-secrets (development), environment variables or a secret store (other environments), for
/// example <c>Patients__OtpSecrets__CurrentKeyId=k2026a</c> and <c>Patients__OtpSecrets__Keys__k2026a=&lt;base64&gt;</c>.
/// Never commit a key and never put one in appsettings files.</para>
/// <para><b>Rotation:</b> add a new key id, switch <see cref="CurrentKeyId"/> to it (new challenges use it), keep the old
/// key at least as long as <c>Patients:Otp:CodeLifetimeMinutes</c> (challenges remember their key id), then remove
/// it. Challenges whose key was removed simply become unusable (the patient requests a new code).</para>
/// <para><b>Fail closed:</b> without a valid current key, OTP and booking answer 503. There is no default key in
/// any environment.</para>
/// </remarks>
public sealed class OtpSecretOptions
{
    public const string SectionName = "Patients:OtpSecrets";

    /// <summary>Minimum key size: 256 bits (the HMAC-SHA256 block-size-safe minimum we accept).</summary>
    public const int MinKeyBytes = 32;

    /// <summary>Id of the key used for new challenges (1–32 characters: letters, digits, '-' or '_').</summary>
    public string? CurrentKeyId { get; set; }

    /// <summary>Key id → base64-encoded random key of at least 32 bytes.</summary>
    public Dictionary<string, string> Keys { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>Validated keys. Never logged or serialized; <see cref="ToString"/> prints key ids only.</summary>
internal sealed partial class OtpKeyRing
{
    private static readonly byte[] Domain = Encoding.ASCII.GetBytes("dentalclinic.otp.v1\0");
    private readonly IReadOnlyDictionary<string, byte[]> keys;

    private OtpKeyRing(string currentKeyId, IReadOnlyDictionary<string, byte[]> keys)
    {
        CurrentKeyId = currentKeyId;
        this.keys = keys;
    }

    public string CurrentKeyId { get; }

    public bool HasKey(string keyId) => keys.ContainsKey(keyId);

    /// <summary>
    /// HMAC-SHA256(key, domain ‖ salt ‖ challengeId ‖ code). The per-challenge salt and id give domain separation;
    /// the secret key is what makes offline guessing impossible without the server.
    /// </summary>
    public byte[]? Mac(string keyId, byte[] salt, Guid challengeId, string code)
    {
        if (!keys.TryGetValue(keyId, out var key))
        {
            return null;
        }

        var codeBytes = Encoding.ASCII.GetBytes(code);
        var input = new byte[Domain.Length + salt.Length + 16 + codeBytes.Length];
        Domain.CopyTo(input, 0);
        salt.CopyTo(input, Domain.Length);
        challengeId.ToByteArray().CopyTo(input, Domain.Length + salt.Length);
        codeBytes.CopyTo(input, Domain.Length + salt.Length + 16);
        return HMACSHA256.HashData(key, input);
    }

    public override string ToString() => $"OtpKeyRing {{ CurrentKeyId = {CurrentKeyId}, KeyIds = [{string.Join(", ", keys.Keys)}] }}";

    /// <summary>Builds the ring or reports why it is invalid. Error messages name keys, never values.</summary>
    internal static OtpKeyRing? Create(OtpSecretOptions options, List<string> errors)
    {
        const string section = OtpSecretOptions.SectionName;
        var decoded = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (id, value) in options.Keys)
        {
            if (!KeyIdFormat().IsMatch(id))
            {
                errors.Add($"{section}:Keys contains an invalid key id (1-32 characters: letters, digits, '-' or '_').");
                continue;
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(value ?? string.Empty);
            }
            catch (FormatException)
            {
                errors.Add($"{section}:Keys:{id} is not valid base64.");
                continue;
            }

            if (bytes.Length < OtpSecretOptions.MinKeyBytes)
            {
                errors.Add($"{section}:Keys:{id} must decode to at least {OtpSecretOptions.MinKeyBytes} random bytes.");
                continue;
            }

            decoded[id] = bytes;
        }

        if (string.IsNullOrWhiteSpace(options.CurrentKeyId))
        {
            errors.Add($"{section}:CurrentKeyId is not set (a server-side OTP key is required; none is built in).");
        }
        else if (!decoded.ContainsKey(options.CurrentKeyId))
        {
            errors.Add($"{section}:CurrentKeyId '{options.CurrentKeyId}' has no valid entry in {section}:Keys.");
        }

        return errors.Count == 0 ? new OtpKeyRing(options.CurrentKeyId!, decoded) : null;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,32}$")]
    private static partial Regex KeyIdFormat();
}
