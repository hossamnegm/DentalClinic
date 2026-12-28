namespace DentalClinic.Modules.Patients.Domain;

/// <summary>
/// Recorded sex (OD-PAT-02a, DEC-034). <c>NULL</c> means not recorded. No default, never inferred from a name, no third
/// value, and never used for an access, booking or clinical decision.
/// </summary>
internal static class Sexes
{
    public const string Male = "male";
    public const string Female = "female";

    public static readonly string[] All = [Male, Female];
}

/// <summary>The kinds of in-person patient confirmation events (EDHR-002C-V).</summary>
internal static class VerificationActions
{
    /// <summary>First confirmation of an unconfirmed record.</summary>
    public const string Verified = "verified";

    /// <summary>A confirmed record's name, DOB, precision or sex corrected, with a reason and a new confirmation.</summary>
    public const string Corrected = "corrected";

    /// <summary>Confirmation removed (with a reason; also by quarantine).</summary>
    public const string Revoked = "revoked";

    /// <summary>An identity mismatch found at confirmation; opens a review case and changes no status.</summary>
    public const string Rejected = "rejected";

    public static readonly string[] All = [Verified, Corrected, Revoked, Rejected];
}

/// <summary>The only confirmation method (OD-PAT-02b). No identity document is required, inspected or recorded.</summary>
internal static class ConfirmationMethods
{
    public const string InPersonPatientConfirmation = "in_person_patient_confirmation";
}

/// <summary>Reason codes of a rejection (identity mismatch), and the system code of a revocation by quarantine.</summary>
internal static class ConfirmationReasonCodes
{
    public const string DetailsMismatch = "details_mismatch";
    public const string DifferentPerson = "different_person";
    public const string Other = "other";

    /// <summary>Revocation appended by the 002B quarantine of a confirmed record.</summary>
    public const string Quarantined = "quarantined";

    /// <summary>Codes a staff member may choose for a rejection.</summary>
    public static readonly string[] Rejection = [DetailsMismatch, DifferentPerson, Other];
}

/// <summary>
/// One append-only in-person confirmation event (OD-VER-T2). The record's <c>identity_status</c> and
/// <c>current_verification_id</c> are the projection; this row is the evidence. Bound to the record version it produced
/// (unique per version), so evidence can never be reused for a later version. Contains no identity document data.
/// </summary>
internal sealed class PatientIdentityVerification
{
    public const int MaxNoteLength = 300;
    public const int MaxReasonLength = 500;

    private PatientIdentityVerification()
    {
    }

    public PatientIdentityVerification(
        Guid patientId, int patientVersion, string action, Guid actorStaffId, DateTime nowUtc, string? idempotencyKey, byte[]? requestFingerprint)
    {
        Id = Guid.CreateVersion7();
        PatientId = patientId;
        PatientVersion = patientVersion;
        Action = action;
        ActorStaffId = actorStaffId;
        CreatedAtUtc = nowUtc;
        IdempotencyKey = idempotencyKey;
        RequestFingerprint = requestFingerprint;
    }

    public Guid Id { get; private set; }

    public Guid PatientId { get; private set; }

    /// <summary>The record version this event produced.</summary>
    public int PatientVersion { get; private set; }

    /// <summary>One of <see cref="VerificationActions"/>.</summary>
    public string Action { get; private set; } = string.Empty;

    /// <summary><see cref="ConfirmationMethods.InPersonPatientConfirmation"/> for confirmations and corrections; else null.</summary>
    public string? Method { get; private set; }

    /// <summary>True for confirmations and corrections: the patient was present and stated the details.</summary>
    public bool? InPersonConfirmed { get; private set; }

    public string? Note { get; private set; }

    // Confirmed values (verified/corrected only).
    public string? FullName { get; private set; }

    public DateOnly? DateOfBirth { get; private set; }

    public string? DobPrecision { get; private set; }

    public string? Sex { get; private set; }

    public string? ReasonCode { get; private set; }

    public string? Reason { get; private set; }

    /// <summary>Rejections only: the <c>verification_mismatch</c> case this rejection opened or re-occurred on.</summary>
    public Guid? ReviewCaseId { get; private set; }

    public Guid ActorStaffId { get; private set; }

    public string? IdempotencyKey { get; private set; }

    public byte[]? RequestFingerprint { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }

    public PatientIdentityVerification WithConfirmedValues(string fullName, DateOnly dateOfBirth, string dobPrecision, string sex, string? note)
    {
        Method = ConfirmationMethods.InPersonPatientConfirmation;
        InPersonConfirmed = true;
        FullName = fullName;
        DateOfBirth = dateOfBirth;
        DobPrecision = dobPrecision;
        Sex = sex;
        Note = note;
        return this;
    }

    public PatientIdentityVerification WithReason(string? reasonCode, string? reason)
    {
        ReasonCode = reasonCode;
        Reason = reason;
        return this;
    }

    public PatientIdentityVerification WithNote(string? note)
    {
        Note = note;
        return this;
    }

    public PatientIdentityVerification ForReviewCase(Guid reviewCaseId)
    {
        ReviewCaseId = reviewCaseId;
        return this;
    }
}
