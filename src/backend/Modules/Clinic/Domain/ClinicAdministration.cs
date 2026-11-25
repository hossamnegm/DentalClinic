namespace DentalClinic.Modules.Clinic.Domain;

/// <summary>
/// Append-only staff configuration audit (MVP-007): who changed which clinic object, how and when, written in the same
/// transaction as the change. The database rejects UPDATE and DELETE. No names, notes, prices or patient data: ids,
/// types and the change kind only.
/// </summary>
internal sealed class ConfigurationAuditEntry
{
    private ConfigurationAuditEntry()
    {
    }

    public ConfigurationAuditEntry(Guid staffAccountId, string entityType, Guid entityId, Guid? doctorId, string change, int? versionAfter, DateTime occurredAtUtc)
    {
        Id = Guid.CreateVersion7();
        StaffAccountId = staffAccountId;
        EntityType = entityType;
        EntityId = entityId;
        DoctorId = doctorId;
        Change = change;
        VersionAfter = versionAfter;
        OccurredAtUtc = occurredAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid StaffAccountId { get; private set; }

    /// <summary>doctor, service, doctor_service, working_hours, closure.</summary>
    public string EntityType { get; private set; } = string.Empty;

    public Guid EntityId { get; private set; }

    /// <summary>The doctor whose schedule the change concerns, when there is one.</summary>
    public Guid? DoctorId { get; private set; }

    /// <summary>created, updated, activated, deactivated, deleted, assigned, unassigned.</summary>
    public string Change { get; private set; } = string.Empty;

    public int? VersionAfter { get; private set; }

    public DateTime OccurredAtUtc { get; private set; }
}

/// <summary>
/// Idempotency record of one staff create command (MVP-007): unique per (staff account, Idempotency-Key), bound to a
/// request fingerprint; an exact replay returns the stored result, a different request with the same key is a
/// conflict. Purged after the retention period.
/// </summary>
internal sealed class ClinicAdminOperation
{
    private ClinicAdminOperation()
    {
    }

    public ClinicAdminOperation(Guid staffAccountId, string key, byte[] requestFingerprint, int responseStatus, string responseBody, DateTime createdAtUtc, DateTime expiresAtUtc)
    {
        Id = Guid.CreateVersion7();
        StaffAccountId = staffAccountId;
        Key = key;
        RequestFingerprint = requestFingerprint;
        ResponseStatus = responseStatus;
        ResponseBody = responseBody;
        CreatedAtUtc = createdAtUtc;
        ExpiresAtUtc = expiresAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid StaffAccountId { get; private set; }

    public string Key { get; private set; } = string.Empty;

    public byte[] RequestFingerprint { get; private set; } = [];

    public int ResponseStatus { get; private set; }

    public string ResponseBody { get; private set; } = string.Empty;

    public DateTime CreatedAtUtc { get; private set; }

    public DateTime ExpiresAtUtc { get; private set; }
}
