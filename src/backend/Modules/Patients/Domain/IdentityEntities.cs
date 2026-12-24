namespace DentalClinic.Modules.Patients.Domain;

/// <summary>
/// EDHR-002B identity statuses. There is deliberately no <c>verified</c> value: formal verification belongs to
/// EDHR-002C and the database CHECK refuses it.
/// </summary>
internal static class IdentityStatuses
{
    public const string Unverified = "unverified";
    public const string Provisional = "provisional";
    public const string Quarantined = "quarantined";

    /// <summary>
    /// EDHR-002C-V (DEC-034): name, exact date of birth and sex confirmed IN PERSON by a doctor or clinic_admin
    /// (operational patient confirmation). It never means that an identity document was inspected or that legal identity
    /// was certified, and it grants no access.
    /// </summary>
    public const string Verified = "verified";
}

internal static class GrantSources
{
    /// <summary>Created by the M2 migration from the legacy phone column, backdated to the record's creation.</summary>
    public const string LegacyBackfill = "legacy_backfill";

    /// <summary>Created by the compatibility trigger for an insert by a rolled-back EDHR-002A build.</summary>
    public const string Compatibility = "compatibility";

    public const string Otp = "otp";
    public const string Staff = "staff";
}

internal static class ContactOwners
{
    public const string Self = "self";
    public const string Guardian = "guardian";
    public const string Other = "other";

    /// <summary>Not recorded: legacy and phone-only contacts. Nothing is guessed.</summary>
    public const string Unknown = "unknown";
}

internal static class ReviewKinds
{
    public const string ProvisionalBooking = "provisional_booking";
    public const string NameMismatch = "name_mismatch";
    public const string LegacyAmbiguous = "legacy_ambiguous";
    public const string PhoneThreshold = "phone_threshold";
    public const string Quarantine = "quarantine";

    /// <summary>EDHR-002C-V (OD-VER-06): an in-person confirmation found that the person does not match the record.</summary>
    public const string VerificationMismatch = "verification_mismatch";

    public static readonly string[] All = [ProvisionalBooking, NameMismatch, LegacyAmbiguous, PhoneThreshold, Quarantine, VerificationMismatch];
}

/// <summary>Why a case was opened (a code, never free text).</summary>
internal static class ReviewSignals
{
    public const string NameMismatch = "name_mismatch";
    public const string NoMatch = "no_match";
    public const string AmbiguousName = "ambiguous_name";
    public const string QuarantinedOnly = "quarantined_only";
    public const string QuarantinedRecord = "quarantined_record";
    public const string ProvisionalThreshold = "provisional_threshold";
    public const string BookingSignals = "booking_signals";
    public const string StaffQuarantine = "staff_quarantine";

    /// <summary>A first online booking of a phone that other records hold as a contact only.</summary>
    public const string ContactOnlyRecord = "contact_only_record";

    /// <summary>EDHR-002C: the phone's only granted record was merged (no new booking is filed under it).</summary>
    public const string MergedRecord = "merged_record";

    /// <summary>EDHR-002C: after activation, every granted record of the phone is merged or quarantined.</summary>
    public const string MergedOnly = "merged_only";

    /// <summary>EDHR-002C-V: a doctor or clinic_admin recorded an identity mismatch at in-person confirmation.</summary>
    public const string InPersonMismatch = "in_person_mismatch";
}

internal static class ReviewStatuses
{
    public const string Open = "open";
    public const string Resolved = "resolved";
}

/// <summary>
/// How staff closed a review case. Closing a case never verifies an identity and never changes a record, booking or
/// grant by itself.
/// </summary>
internal static class ReviewResolutions
{
    public const string Reviewed = "reviewed";
    public const string NameCorrected = "name_corrected";
    public const string RecordQuarantined = "record_quarantined";
    public const string SeparateRecords = "separate_records";

    public static readonly string[] All = [Reviewed, NameCorrected, RecordQuarantined, SeparateRecords];
}

/// <summary>One-way markers. A row can be inserted once and never changed or removed (database triggers).</summary>
internal static class IdentityMarkerNames
{
    /// <summary>Phone sharing activation. Refused by this release outside synthetic test databases.</summary>
    public const string PhoneSharingActivation = "phone_sharing_activation";

    /// <summary>The first administrative name correction: closes application rollback permanently.</summary>
    public const string FirstNameCorrection = "first_name_correction";

    /// <summary>
    /// The first in-person patient confirmation (EDHR-002C-V): written by the database on first use; closes application
    /// rollback permanently. The name predates DEC-034 and is kept to avoid a rename.
    /// </summary>
    public const string FirstFormalVerification = "first_formal_verification";

    /// <summary>
    /// The one-way gate of in-person patient confirmation (OD-VER-T3), off by default. Refused by this release outside
    /// synthetic test databases; turning it on anywhere else needs a separate authorization (OD-VER-02).
    /// </summary>
    public const string PatientConfirmationEnabled = "patient_confirmation_enabled";

    public static readonly string[] All = [PhoneSharingActivation, FirstNameCorrection, FirstFormalVerification, PatientConfirmationEnabled];
}

/// <summary>How to reach a patient. Grants nothing. Ended, never deleted.</summary>
internal sealed class ContactPoint
{
    private ContactPoint()
    {
    }

    public ContactPoint(Guid patientId, string phoneE164, bool isPrimary, DateTime nowUtc, Guid? staffId)
    {
        Id = Guid.CreateVersion7();
        PatientId = patientId;
        Kind = "phone";
        Value = phoneE164;
        BelongsTo = ContactOwners.Unknown;
        IsPrimary = isPrimary;
        CreatedAtUtc = nowUtc;
        CreatedByStaffId = staffId;
    }

    public Guid Id { get; private set; }

    public Guid PatientId { get; private set; }

    public string Kind { get; private set; } = "phone";

    public string Value { get; private set; } = string.Empty;

    public string BelongsTo { get; private set; } = ContactOwners.Unknown;

    public bool IsPrimary { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }

    public Guid? CreatedByStaffId { get; private set; }

    public DateTime? EndedAtUtc { get; private set; }

    public Guid? EndedByStaffId { get; private set; }

    public void SetPrimary(bool primary) => IsPrimary = primary;

    public void End(Guid staffId, DateTime nowUtc)
    {
        EndedAtUtc ??= nowUtc;
        EndedByStaffId ??= staffId;
        IsPrimary = false;
    }
}

/// <summary>
/// Permission for the holder of one phone to create and self-manage bookings of one record. Nothing else. Immutable
/// except one controlled revocation; never deleted (database triggers).
/// </summary>
internal sealed class ChannelGrant
{
    private ChannelGrant()
    {
    }

    public ChannelGrant(Guid patientId, string phoneE164, string source, DateTime nowUtc, Guid? staffId = null, string? reason = null)
    {
        Id = Guid.CreateVersion7();
        PatientId = patientId;
        PhoneE164 = phoneE164;
        Source = source;
        GrantedAtUtc = nowUtc;
        GrantedByStaffId = staffId;
        GrantReason = reason;
    }

    public Guid Id { get; private set; }

    public Guid PatientId { get; private set; }

    public string PhoneE164 { get; private set; } = string.Empty;

    public string Source { get; private set; } = string.Empty;

    public DateTime GrantedAtUtc { get; private set; }

    public Guid? GrantedByStaffId { get; private set; }

    /// <summary>Staff-entered administrative reason (personal data; never logged or audited).</summary>
    public string? GrantReason { get; private set; }

    public DateTime? RevokedAtUtc { get; private set; }

    public Guid? RevokedByStaffId { get; private set; }

    public string? RevokeReason { get; private set; }

    public void Revoke(Guid staffId, string reason, DateTime nowUtc)
    {
        if (RevokedAtUtc is null)
        {
            RevokedAtUtc = nowUtc > GrantedAtUtc ? nowUtc : GrantedAtUtc;
            RevokedByStaffId = staffId;
            RevokeReason = reason;
        }
    }
}

/// <summary>An item of the staff review queue. It flags something to look at; it never attributes anything.</summary>
internal sealed class ReviewCase
{
    private ReviewCase()
    {
    }

    public ReviewCase(Guid patientId, string kind, string signal, string dedupeKey, DateTime nowUtc, string? phoneE164 = null, string? declaredName = null, string? note = null)
    {
        Id = Guid.CreateVersion7();
        PatientId = patientId;
        Kind = kind;
        Signal = signal;
        DedupeKey = dedupeKey;
        Status = ReviewStatuses.Open;
        PhoneE164 = phoneE164;
        DeclaredName = declaredName;
        Note = note;
        Occurrences = 1;
        OpenedAtUtc = nowUtc;
        LastSeenAtUtc = nowUtc;
        Version = 1;
    }

    public Guid Id { get; private set; }

    public Guid PatientId { get; private set; }

    public string Kind { get; private set; } = string.Empty;

    public string Signal { get; private set; } = string.Empty;

    /// <summary>At most one OPEN case per key. May contain a phone: personal data.</summary>
    public string DedupeKey { get; private set; } = string.Empty;

    public string Status { get; private set; } = ReviewStatuses.Open;

    public string? PhoneE164 { get; private set; }

    public string? DeclaredName { get; private set; }

    public string? Note { get; private set; }

    public int Occurrences { get; private set; }

    public DateTime OpenedAtUtc { get; private set; }

    public DateTime LastSeenAtUtc { get; private set; }

    public DateTime? ResolvedAtUtc { get; private set; }

    public Guid? ResolvedByStaffId { get; private set; }

    public string? Resolution { get; private set; }

    public string? ResolutionReason { get; private set; }

    public int Version { get; private set; }

    public void SeenAgain(Guid latestPatientId, DateTime nowUtc)
    {
        PatientId = latestPatientId;
        Occurrences++;
        LastSeenAtUtc = nowUtc;
        Version++;
    }

    public void Resolve(string resolution, string reason, Guid staffId, DateTime nowUtc)
    {
        Status = ReviewStatuses.Resolved;
        Resolution = resolution;
        ResolutionReason = reason;
        ResolvedByStaffId = staffId;
        ResolvedAtUtc = nowUtc;
        Version++;
    }
}

/// <summary>
/// Protected, append-only evidence of one administrative name correction. Visible only through authorized patient
/// access; never copied into logs or the security/access audit. It is NOT an identity verification.
/// </summary>
internal sealed class NameRevision
{
    private NameRevision()
    {
    }

    public NameRevision(Guid patientId, int version, string oldName, string newName, string reason, Guid staffId, DateTime nowUtc)
    {
        PatientId = patientId;
        Version = version;
        OldName = oldName;
        NewName = newName;
        Reason = reason;
        CorrectedByStaffId = staffId;
        CorrectedAtUtc = nowUtc;
    }

    public Guid PatientId { get; private set; }

    /// <summary>The record version this correction produced.</summary>
    public int Version { get; private set; }

    public string OldName { get; private set; } = string.Empty;

    public string NewName { get; private set; } = string.Empty;

    public string Reason { get; private set; } = string.Empty;

    public Guid CorrectedByStaffId { get; private set; }

    public DateTime CorrectedAtUtc { get; private set; }
}

internal static class ChannelChangeActions
{
    public const string PhoneChange = "phone_change";
    public const string Revoke = "revoke";
    public const string PhoneReassigned = "phone_reassigned";
}

/// <summary>
/// Append-only evidence of one administrative contact/grant change confirmed in person: what changed and why. The
/// reasons are personal data and never reach logs or the access audit. It is not an identity verification.
/// </summary>
internal sealed class ChannelChange
{
    private ChannelChange()
    {
    }

    public ChannelChange(
        Guid patientId, string action, string? oldPhoneE164, string? newPhoneE164, string reason, string? keptOldGrantReason, Guid staffId,
        DateTime nowUtc)
    {
        Id = Guid.CreateVersion7();
        PatientId = patientId;
        Action = action;
        OldPhoneE164 = oldPhoneE164;
        NewPhoneE164 = newPhoneE164;
        Reason = reason;
        KeptOldGrantReason = keptOldGrantReason;
        ChangedByStaffId = staffId;
        ChangedAtUtc = nowUtc;
    }

    public Guid Id { get; private set; }

    public Guid PatientId { get; private set; }

    public string Action { get; private set; } = string.Empty;

    public string? OldPhoneE164 { get; private set; }

    public string? NewPhoneE164 { get; private set; }

    public string Reason { get; private set; } = string.Empty;

    /// <summary>Non-null exactly when the old grant was explicitly kept.</summary>
    public string? KeptOldGrantReason { get; private set; }

    public Guid ChangedByStaffId { get; private set; }

    public DateTime ChangedAtUtc { get; private set; }
}

internal sealed class IdentityMarker
{
    private IdentityMarker()
    {
    }

    public string Marker { get; private set; } = string.Empty;

    public DateTime RecordedAtUtc { get; private set; }

    public Guid RecordedByStaffId { get; private set; }
}
