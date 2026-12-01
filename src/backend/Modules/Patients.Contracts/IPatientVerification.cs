namespace DentalClinic.Modules.Patients.Contracts;

/// <summary>
/// Verified patient identity for other modules (Booking). Implemented and registered by the Patients module,
/// which owns the <c>patients</c> schema. Callers never see OTP codes or proof hashes.
/// </summary>
public interface IPatientVerification
{
    /// <summary>
    /// True only when phone verification is fully configured (approved policy values and an OTP transport).
    /// When false no proof can exist, and callers must refuse patient actions (fail closed).
    /// </summary>
    bool IsEnabled { get; }

    /// <summary>
    /// Resolves an opaque verification token issued by <c>POST /api/otp/verify</c>. The token is compared by
    /// hash only. Single use is NOT tracked here: the consumer enforces it in its own transaction (Booking stores
    /// <see cref="VerifiedProof.ProofId"/> under a unique constraint).
    /// </summary>
    Task<VerifiedProofResult> ResolveProofAsync(string token, CancellationToken cancellationToken);

    /// <summary>
    /// <b>Replay-only.</b> Resolves an authentic token even if its proof has expired, so a consumer can return an
    /// already committed result for that exact proof (Booking: identical idempotent request within the receipt
    /// retention window). Callers must NEVER use an expired proof to authorize anything new; check
    /// <see cref="VerifiedProof.IsExpired"/>.
    /// </summary>
    Task<VerifiedProofResult> AuthenticateProofForReplayAsync(string token, CancellationToken cancellationToken);
}

public enum VerifiedProofStatus
{
    /// <summary>The token belongs to a proof that has not expired. <see cref="VerifiedProofResult.Proof"/> is set.</summary>
    Valid = 0,

    /// <summary>Unknown, malformed or expired token. The reasons are deliberately not distinguished.</summary>
    Invalid = 1,
}

public sealed record VerifiedProofResult(VerifiedProofStatus Status, VerifiedProof? Proof)
{
    public static VerifiedProofResult Invalid { get; } = new(VerifiedProofStatus.Invalid, null);

    public static VerifiedProofResult Valid(VerifiedProof proof) => new(VerifiedProofStatus.Valid, proof);
}

/// <summary>A verified phone, bound to one patient. Contains ids only (no name or phone).</summary>
public sealed record VerifiedProof(Guid ProofId, Guid PatientId, DateTime ExpiresAtUtc)
{
    public bool IsExpired(DateTime nowUtc) => ExpiresAtUtc <= nowUtc;
}

/// <summary>
/// Patient contact details. Used by Notifications at dispatch time (so outbox payloads carry no PII) and by Booking's
/// admin appointment list behind admin authorization. Never exposed to anonymous callers.
/// </summary>
public interface IPatientContactReader
{
    Task<PatientContact?> GetContactAsync(Guid patientId, CancellationToken cancellationToken);

    /// <summary>
    /// Batched lookup for authorized staff views (Booking's admin appointment list): one call per page, never per row.
    /// At most <see cref="MaxIdsPerCall"/> ids; unknown ids are absent. Callers must only use it behind admin authorization.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, PatientContact>> GetContactsAsync(IReadOnlyCollection<Guid> patientIds, CancellationToken cancellationToken);

    const int MaxIdsPerCall = 500;
}

/// <param name="PhoneE164">The record's CURRENT primary contact phone, or null (an ended number is never returned).</param>
/// <param name="RecordNumber">EDHR-002B record number; staff views only.</param>
public sealed record PatientContact(Guid PatientId, string FullName, string? PhoneE164, string RecordNumber)
{
    /// <summary>Never print PII (records generate ToString from all members).</summary>
    public override string ToString() => $"PatientContact {{ PatientId = {PatientId} }}";
}
