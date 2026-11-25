namespace DentalClinic.Modules.Booking.Domain;

/// <summary>Staff actions recorded in the appointment history.</summary>
internal enum AppointmentAction
{
    StatusChanged = 1,
    Cancelled = 2,
    Rescheduled = 3,
}

/// <summary>Who performed a history action (MVP-009, DEC-022). Rows written before MVP-009 are all <see cref="Staff"/>.</summary>
internal enum HistoryActor
{
    Staff = 1,
    Patient = 2,
}

/// <summary>
/// Append-only change history (MVP-006). One row per committed action, written in the same transaction as the
/// change. The database rejects UPDATE and DELETE on this table (trigger). The staff account id comes from the server's
/// authenticated principal, never from the request body. MVP-009: a patient self-service cancellation is recorded with
/// actor <see cref="HistoryActor.Patient"/> and the verified patient id, and NO staff id (never a fabricated account);
/// a CHECK constraint enforces exactly one actor id. No patient name or phone is stored here.
/// </summary>
internal sealed class AppointmentHistoryEntry
{
    public const int ReasonMaxLength = 500;

    private AppointmentHistoryEntry()
    {
    }

    public AppointmentHistoryEntry(
        Guid id, Guid appointmentId, Guid operationId, AppointmentAction action, Guid staffAccountId,
        AppointmentStatus fromStatus, AppointmentStatus toStatus,
        DateTime fromStartAtUtc, DateTime fromEndAtUtc, DateTime toStartAtUtc, DateTime toEndAtUtc,
        string? reason, int versionAfter, DateTime occurredAtUtc, string fromTimeZoneId, string toTimeZoneId)
    {
        FromTimeZoneId = fromTimeZoneId;
        ToTimeZoneId = toTimeZoneId;
        Actor = HistoryActor.Staff;
        Id = id;
        AppointmentId = appointmentId;
        OperationId = operationId;
        Action = action;
        StaffAccountId = staffAccountId;
        FromStatus = fromStatus;
        ToStatus = toStatus;
        FromStartAtUtc = fromStartAtUtc;
        FromEndAtUtc = fromEndAtUtc;
        ToStartAtUtc = toStartAtUtc;
        ToEndAtUtc = toEndAtUtc;
        Reason = reason;
        VersionAfter = versionAfter;
        OccurredAtUtc = occurredAtUtc;
    }

    /// <summary>A patient's own cancellation (MVP-009): actor patient, no staff id, no reason text.</summary>
    public static AppointmentHistoryEntry PatientCancelled(
        Guid id, Guid appointmentId, Guid operationId, Guid patientId, AppointmentStatus fromStatus,
        DateTime startAtUtc, DateTime endAtUtc, int versionAfter, DateTime occurredAtUtc, string timeZoneId) =>
        new()
        {
            Id = id,
            AppointmentId = appointmentId,
            OperationId = operationId,
            Action = AppointmentAction.Cancelled,
            Actor = HistoryActor.Patient,
            StaffAccountId = null,
            PatientActorId = patientId,
            FromStatus = fromStatus,
            ToStatus = AppointmentStatus.Cancelled,
            FromStartAtUtc = startAtUtc,
            FromEndAtUtc = endAtUtc,
            ToStartAtUtc = startAtUtc,
            ToEndAtUtc = endAtUtc,
            Reason = null,
            VersionAfter = versionAfter,
            OccurredAtUtc = occurredAtUtc,
            FromTimeZoneId = timeZoneId,
            ToTimeZoneId = timeZoneId,
        };

    public Guid Id { get; private set; }

    public Guid AppointmentId { get; private set; }

    public HistoryActor Actor { get; private set; }

    /// <summary>The verified patient who acted (actor patient only).</summary>
    public Guid? PatientActorId { get; private set; }

    /// <summary>The admin or patient operation (idempotency record) that produced this row; unique.</summary>
    public Guid OperationId { get; private set; }

    public AppointmentAction Action { get; private set; }

    /// <summary>The acting staff account (actor staff only).</summary>
    public Guid? StaffAccountId { get; private set; }

    public AppointmentStatus FromStatus { get; private set; }

    public AppointmentStatus ToStatus { get; private set; }

    public DateTime FromStartAtUtc { get; private set; }

    public DateTime FromEndAtUtc { get; private set; }

    public DateTime ToStartAtUtc { get; private set; }

    public DateTime ToEndAtUtc { get; private set; }

    public string? Reason { get; private set; }

    /// <summary>Clinic zone of the previous interval (the original booking zone before a first reschedule).</summary>
    public string FromTimeZoneId { get; private set; } = string.Empty;

    /// <summary>Clinic zone of the interval after this change.</summary>
    public string ToTimeZoneId { get; private set; } = string.Empty;

    public int VersionAfter { get; private set; }

    public DateTime OccurredAtUtc { get; private set; }
}

/// <summary>
/// Idempotency record of one staff command (MVP-006). Scope: (staff account, Idempotency-Key) is unique. The record
/// binds the key to the operation, the appointment and a fingerprint of the request; an exact replay returns the stored
/// result, a different request with the same key is a conflict. Separate from the patient booking records, which are
/// never touched by staff operations. Purged after the retention period.
/// </summary>
internal sealed class AdminOperationRecord
{
    private AdminOperationRecord()
    {
    }

    public AdminOperationRecord(
        Guid id, Guid staffAccountId, string key, AppointmentAction operation, Guid appointmentId, byte[] requestFingerprint,
        string responseBody, DateTime createdAtUtc, DateTime expiresAtUtc)
    {
        Id = id;
        StaffAccountId = staffAccountId;
        Key = key;
        Operation = operation;
        AppointmentId = appointmentId;
        RequestFingerprint = requestFingerprint;
        ResponseBody = responseBody;
        CreatedAtUtc = createdAtUtc;
        ExpiresAtUtc = expiresAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid StaffAccountId { get; private set; }

    public string Key { get; private set; } = string.Empty;

    public AppointmentAction Operation { get; private set; }

    public Guid AppointmentId { get; private set; }

    public byte[] RequestFingerprint { get; private set; } = [];

    /// <summary>The committed result (no patient name or phone).</summary>
    public string ResponseBody { get; private set; } = string.Empty;

    public DateTime CreatedAtUtc { get; private set; }

    public DateTime ExpiresAtUtc { get; private set; }
}

/// <summary>
/// Outbox payloads of staff and (MVP-009) patient changes; <c>actor</c> says which. Ids and times only: no patient name, phone or reason. These types are written
/// now but NOT dispatched yet: the Notifications contract only supports confirmations, so the dispatcher claims only
/// supported types and these stay pending (never dead-lettered) until a notification policy and contract exist.
/// </summary>
internal static class LifecycleEvents
{
    public const string StatusChangedType = "booking.appointment_status_changed.v1";
    public const string CancelledType = "booking.appointment_cancelled.v1";
    public const string RescheduledType = "booking.appointment_rescheduled.v1";

    public static string TypeFor(AppointmentAction action) => action switch
    {
        AppointmentAction.StatusChanged => StatusChangedType,
        AppointmentAction.Cancelled => CancelledType,
        AppointmentAction.Rescheduled => RescheduledType,
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };
}

internal sealed record AppointmentChangedEvent(
    Guid MessageId,
    Guid AppointmentId,
    string Reference,
    Guid PatientId,
    Guid DoctorId,
    Guid ServiceId,
    string Action,
    string FromStatus,
    string ToStatus,
    DateTime PreviousStartAtUtc,
    DateTime StartAtUtc,
    string TimeZoneId,
    DateTime OccurredAtUtc,
    string Actor = "staff");

/// <summary>
/// Idempotency record of one patient self-service cancellation (MVP-009, DEC-022). Scope: (verified patient,
/// Idempotency-Key) is unique, and at most ONE patient cancellation exists per appointment. Written in the cancellation
/// transaction, so it exists if and only if the cancellation committed. The response body holds no name or phone.
/// Purged after the retention period like the other idempotency records.
/// </summary>
internal sealed class PatientOperationRecord
{
    private PatientOperationRecord()
    {
    }

    public PatientOperationRecord(
        Guid id, Guid patientId, string key, Guid appointmentId, Guid managementProofId, byte[] requestFingerprint,
        string responseBody, DateTime createdAtUtc, DateTime expiresAtUtc)
    {
        Id = id;
        PatientId = patientId;
        Key = key;
        AppointmentId = appointmentId;
        ManagementProofId = managementProofId;
        RequestFingerprint = requestFingerprint;
        ResponseBody = responseBody;
        CreatedAtUtc = createdAtUtc;
        ExpiresAtUtc = expiresAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid PatientId { get; private set; }

    public string Key { get; private set; } = string.Empty;

    public Guid AppointmentId { get; private set; }

    /// <summary>The management proof that authorized the cancellation (audit; ids only).</summary>
    public Guid ManagementProofId { get; private set; }

    public byte[] RequestFingerprint { get; private set; } = [];

    public string ResponseBody { get; private set; } = string.Empty;

    public DateTime CreatedAtUtc { get; private set; }

    public DateTime ExpiresAtUtc { get; private set; }
}
