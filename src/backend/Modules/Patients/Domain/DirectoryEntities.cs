namespace DentalClinic.Modules.Patients.Domain;

/// <summary>What one <see cref="PatientRevision"/> records (EDHR-002C, FR-PAT-10).</summary>
internal static class RevisionActions
{
    public const string Registered = "registered";
    public const string Demographics = "demographics";
    public const string Archived = "archived";
    public const string Reactivated = "reactivated";
    public const string MergedAway = "merged_away";
    public const string MergeTarget = "merge_target";
    public const string MergeReversed = "merge_reversed";
    public const string MergeTargetReversed = "merge_target_reversed";
    public const string ContactAdded = "contact_added";
    public const string ContactEnded = "contact_ended";
    public const string RelationshipAdded = "relationship_added";
    public const string RelationshipEnded = "relationship_ended";

    // EDHR-002C-V: each in-person confirmation event has the revision of the same record version.
    public const string IdentityVerified = "identity_verified";
    public const string IdentityCorrected = "identity_corrected";
    public const string IdentityRevoked = "identity_revoked";
    public const string IdentityRejected = "identity_rejected";

    public static readonly string[] All =
    [
        Registered, Demographics, Archived, Reactivated, MergedAway, MergeTarget, MergeReversed, MergeTargetReversed,
        ContactAdded, ContactEnded, RelationshipAdded, RelationshipEnded,
        IdentityVerified, IdentityCorrected, IdentityRevoked, IdentityRejected,
    ];
}

/// <summary>
/// Append-only snapshot of a record's nonclinical demographics and status after one change, with actor, time and reason.
/// Personal data: visible only through authorized patient access, never copied into logs or the access audit. The
/// database refuses a demographic or status change without the revision of the same version.
/// </summary>
internal sealed class PatientRevision
{
    private PatientRevision()
    {
    }

    public PatientRevision(Guid patientId, int version, string action, string snapshotJson, string? reason, Guid staffId, DateTime nowUtc)
    {
        PatientId = patientId;
        Version = version;
        Action = action;
        Snapshot = snapshotJson;
        Reason = reason;
        ChangedByStaffId = staffId;
        ChangedAtUtc = nowUtc;
    }

    public Guid PatientId { get; private set; }

    /// <summary>The record version this change produced.</summary>
    public int Version { get; private set; }

    public string Action { get; private set; } = string.Empty;

    /// <summary>JSON object of the nonclinical fields after the change.</summary>
    public string Snapshot { get; private set; } = "{}";

    public string? Reason { get; private set; }

    public Guid ChangedByStaffId { get; private set; }

    public DateTime ChangedAtUtc { get; private set; }
}

/// <summary>
/// Nonclinical relationship kinds (OD-LEG-02). <c>guardian</c> is a LABEL: it asserts no legal authority, grants no booking,
/// self-service or clinical access, and no age rule is derived from it.
/// </summary>
internal static class RelationshipKinds
{
    public const string Parent = "parent";
    public const string Guardian = "guardian";
    public const string Spouse = "spouse";
    public const string Child = "child";
    public const string Sibling = "sibling";
    public const string Emergency = "emergency";
    public const string Other = "other";

    public static readonly string[] All = [Parent, Guardian, Spouse, Child, Sibling, Emergency, Other];
}

/// <summary>
/// A family, dependent or emergency-contact link of one record: to another record, or to a person named with a phone.
/// Grants nothing. Ended, never rewritten or deleted (database trigger).
/// </summary>
internal sealed class PatientRelationship
{
    private PatientRelationship()
    {
    }

    public PatientRelationship(
        Guid patientId, string kind, Guid? relatedPatientId, string? relatedName, string? relatedPhone, bool isPrimary, Guid staffId, DateTime nowUtc)
    {
        Id = Guid.CreateVersion7();
        PatientId = patientId;
        Kind = kind;
        RelatedPatientId = relatedPatientId;
        RelatedName = relatedName;
        RelatedPhoneE164 = relatedPhone;
        IsPrimary = isPrimary;
        CreatedAtUtc = nowUtc;
        CreatedByStaffId = staffId;
    }

    public Guid Id { get; private set; }

    public Guid PatientId { get; private set; }

    public string Kind { get; private set; } = string.Empty;

    public Guid? RelatedPatientId { get; private set; }

    public string? RelatedName { get; private set; }

    public string? RelatedPhoneE164 { get; private set; }

    public bool IsPrimary { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }

    public Guid CreatedByStaffId { get; private set; }

    public DateTime? EndedAtUtc { get; private set; }

    public Guid? EndedByStaffId { get; private set; }

    public string? EndReason { get; private set; }

    public void SetPrimary(bool primary) => IsPrimary = primary;

    public void End(Guid staffId, string reason, DateTime nowUtc)
    {
        if (EndedAtUtc is null)
        {
            EndedAtUtc = nowUtc > CreatedAtUtc ? nowUtc : CreatedAtUtc;
            EndedByStaffId = staffId;
            EndReason = reason;
            IsPrimary = false;
        }
    }
}

/// <summary>
/// One controlled merge (doctor only, OD-AUTH-05): immutable except one reversal. Nothing else moves: appointments,
/// subjects, proofs, grants and history rows keep their original patient id.
/// </summary>
internal sealed class PatientMerge
{
    private PatientMerge()
    {
    }

    public PatientMerge(Guid sourceId, Guid targetId, string sourceStatusBefore, string reason, Guid staffId, DateTime nowUtc)
    {
        Id = Guid.CreateVersion7();
        SourcePatientId = sourceId;
        TargetPatientId = targetId;
        SourceStatusBefore = sourceStatusBefore;
        Reason = reason;
        MergedByStaffId = staffId;
        MergedAtUtc = nowUtc;
    }

    public Guid Id { get; private set; }

    public Guid SourcePatientId { get; private set; }

    public Guid TargetPatientId { get; private set; }

    /// <summary><c>active</c> or <c>archived</c>: restored by a reversal.</summary>
    public string SourceStatusBefore { get; private set; } = RecordStatuses.Active;

    public string Reason { get; private set; } = string.Empty;

    public Guid MergedByStaffId { get; private set; }

    public DateTime MergedAtUtc { get; private set; }

    public DateTime? ReversedAtUtc { get; private set; }

    public Guid? ReversedByStaffId { get; private set; }

    public string? ReversalReason { get; private set; }

    public void Reverse(Guid staffId, string reason, DateTime nowUtc)
    {
        ReversedAtUtc = nowUtc > MergedAtUtc ? nowUtc : MergedAtUtc;
        ReversedByStaffId = staffId;
        ReversalReason = reason;
    }
}

/// <summary>A record whose canonical pointer one merge moved (the source and the records already merged into it).</summary>
internal sealed class PatientMergeMember
{
    private PatientMergeMember()
    {
    }

    public PatientMergeMember(Guid mergeId, Guid patientId)
    {
        MergeId = mergeId;
        PatientId = patientId;
    }

    public Guid MergeId { get; private set; }

    public Guid PatientId { get; private set; }
}

/// <summary>
/// Idempotency of one standalone registration: the same staff account and key replay the same record. Only a hash of
/// the request is kept (no personal data).
/// </summary>
internal sealed class PatientRegistrationKey
{
    private PatientRegistrationKey()
    {
    }

    public PatientRegistrationKey(Guid staffId, string key, byte[] fingerprint, Guid patientId, DateTime nowUtc)
    {
        StaffAccountId = staffId;
        Key = key;
        Fingerprint = fingerprint;
        PatientId = patientId;
        CreatedAtUtc = nowUtc;
    }

    public Guid StaffAccountId { get; private set; }

    public string Key { get; private set; } = string.Empty;

    public byte[] Fingerprint { get; private set; } = [];

    public Guid PatientId { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }
}
