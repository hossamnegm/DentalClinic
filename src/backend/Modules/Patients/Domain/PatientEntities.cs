namespace DentalClinic.Modules.Patients.Domain;

/// <summary>A person who verified a phone number. One row per E.164 phone (unique), created race-safely by upsert.</summary>
internal sealed class Patient
{
    public const int FullNameMinLength = 2;
    public const int FullNameMaxLength = 100;

    private Patient()
    {
    }

    public Guid Id { get; private set; }

    /// <summary>Name as last given by the verified phone's owner.</summary>
    public string FullName { get; private set; } = string.Empty;

    /// <summary>Normalized E.164 (DEC-012).</summary>
    public string PhoneE164 { get; private set; } = string.Empty;

    public DateTime CreatedAtUtc { get; private set; }

    public DateTime UpdatedAtUtc { get; private set; }
}

/// <summary>
/// One OTP challenge. Only an HMAC-SHA256 of the code is stored, keyed by a server-side secret that is not in the
/// database (<see cref="KeyId"/> names which key); the code itself exists only in memory while it is handed to the
/// transport. Attempts are counted under a row lock, and a challenge is consumed once.
/// </summary>
internal sealed class OtpChallenge
{
    private OtpChallenge()
    {
    }

    public OtpChallenge(Guid id, string phoneE164, string keyId, byte[] codeSalt, byte[] codeMac, DateTime createdAtUtc, DateTime expiresAtUtc, int maxAttempts)
    {
        Id = id;
        PhoneE164 = phoneE164;
        KeyId = keyId;
        CodeSalt = codeSalt;
        CodeMac = codeMac;
        CreatedAtUtc = createdAtUtc;
        ExpiresAtUtc = expiresAtUtc;
        MaxAttempts = maxAttempts;
    }

    public Guid Id { get; private set; }

    public string PhoneE164 { get; private set; } = string.Empty;

    /// <summary>Id of the server-side HMAC key (<c>Patients:OtpSecrets:Keys</c>) that produced <see cref="CodeMac"/>.</summary>
    public string KeyId { get; private set; } = string.Empty;

    public byte[] CodeSalt { get; private set; } = [];

    /// <summary>HMAC-SHA256(server key, domain, salt, challenge id, code).</summary>
    public byte[] CodeMac { get; private set; } = [];

    public DateTime CreatedAtUtc { get; private set; }

    public DateTime ExpiresAtUtc { get; private set; }

    public int AttemptCount { get; private set; }

    public int MaxAttempts { get; private set; }

    public DateTime? ConsumedAtUtc { get; private set; }

    public bool IsUsable(DateTime nowUtc) => ConsumedAtUtc is null && ExpiresAtUtc > nowUtc && AttemptCount < MaxAttempts;

    public void RegisterAttempt() => AttemptCount++;

    public void Consume(DateTime nowUtc) => ConsumedAtUtc = nowUtc;
}

/// <summary>
/// Proof that a phone was verified, bound to one patient and one challenge. The bearer token is 256 random bits,
/// returned once; only its SHA-256 hash is stored. Expires quickly. Single use is enforced by the consumer
/// (Booking: unique <c>verification_proof_id</c> on appointments).
/// </summary>
internal sealed class VerificationProof
{
    private VerificationProof()
    {
    }

    public VerificationProof(Guid id, byte[] tokenHash, Guid patientId, Guid challengeId, DateTime createdAtUtc, DateTime expiresAtUtc)
    {
        Id = id;
        TokenHash = tokenHash;
        PatientId = patientId;
        ChallengeId = challengeId;
        CreatedAtUtc = createdAtUtc;
        ExpiresAtUtc = expiresAtUtc;
    }

    public Guid Id { get; private set; }

    public byte[] TokenHash { get; private set; } = [];

    public Guid PatientId { get; private set; }

    public Guid ChallengeId { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }

    public DateTime ExpiresAtUtc { get; private set; }
}

/// <summary>
/// MVP-009 (DEC-022): proof that the phone of an OTP challenge was verified FOR MANAGING ONE BOOKING. Separate from
/// <see cref="VerificationProof"/> (booking creation): a token of one kind is never accepted as the other. Bound to the
/// SHA-256 of the normalized booking reference the patient typed, and to the patient that ALREADY owned the verified
/// phone (null when no patient exists: the proof then authorizes nothing, but the response looks the same). Creating it
/// never creates or changes a patient. The bearer token is 256 random bits; only its SHA-256 hash is stored.
/// </summary>
internal sealed class ManagementProof
{
    private ManagementProof()
    {
    }

    public ManagementProof(Guid id, byte[] tokenHash, Guid? patientId, Guid challengeId, byte[] referenceHash, DateTime createdAtUtc, DateTime expiresAtUtc)
    {
        Id = id;
        TokenHash = tokenHash;
        PatientId = patientId;
        ChallengeId = challengeId;
        ReferenceHash = referenceHash;
        CreatedAtUtc = createdAtUtc;
        ExpiresAtUtc = expiresAtUtc;
    }

    public Guid Id { get; private set; }

    public byte[] TokenHash { get; private set; } = [];

    public Guid? PatientId { get; private set; }

    public Guid ChallengeId { get; private set; }

    /// <summary>SHA-256 of the normalized booking reference (Patients does not read Booking data).</summary>
    public byte[] ReferenceHash { get; private set; } = [];

    public DateTime CreatedAtUtc { get; private set; }

    public DateTime ExpiresAtUtc { get; private set; }
}
