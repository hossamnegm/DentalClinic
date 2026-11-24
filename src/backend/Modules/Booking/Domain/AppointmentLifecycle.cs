namespace DentalClinic.Modules.Booking.Domain;

/// <summary>Staff actions recorded in the appointment history.</summary>
internal enum AppointmentAction
{
    StatusChanged = 1,
    Cancelled = 2,
    Rescheduled = 3,
}

/// <summary>
/// Append-only change history (MVP-006). One row per committed staff action, written in the same transaction as the
/// change. The database rejects UPDATE and DELETE on this table (trigger). The staff account id comes from the server's
/// authenticated principal, never from the request body. No patient name or phone is stored here.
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

    public Guid Id { get; private set; }

    public Guid AppointmentId { get; private set; }

    /// <summary>The admin operation (idempotency record) that produced this row; unique.</summary>
    public Guid OperationId { get; private set; }

    public AppointmentAction Action { get; private set; }

    public Guid StaffAccountId { get; private set; }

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
/// Outbox payloads of staff changes. Ids and times only: no patient name, phone or reason. These types are written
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
    DateTime OccurredAtUtc);
