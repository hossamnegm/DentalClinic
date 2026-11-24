namespace DentalClinic.Modules.Booking.Domain;

/// <summary>
/// The committed result of one <c>POST /api/appointments</c>, keyed by the client's <c>Idempotency-Key</c>.
/// Written in the booking transaction, so it exists if and only if the appointment exists. A replay is answered
/// from <see cref="ResponseBody"/> only for the same request fingerprint AND the same verification proof (the
/// bearer), never by key alone. Kept until <see cref="ExpiresAtUtc"/>, then deleted by the outbox worker.
/// </summary>
internal sealed class IdempotencyRecord
{
    private IdempotencyRecord()
    {
    }

    public IdempotencyRecord(
        Guid id, string key, byte[] requestFingerprint, Guid verificationProofId, Guid patientId, Guid appointmentId,
        int responseStatusCode, string responseBody, DateTime createdAtUtc, DateTime expiresAtUtc)
    {
        Id = id;
        Key = key;
        RequestFingerprint = requestFingerprint;
        VerificationProofId = verificationProofId;
        PatientId = patientId;
        AppointmentId = appointmentId;
        ResponseStatusCode = responseStatusCode;
        ResponseBody = responseBody;
        CreatedAtUtc = createdAtUtc;
        ExpiresAtUtc = expiresAtUtc;
    }

    public Guid Id { get; private set; }

    public string Key { get; private set; } = string.Empty;

    /// <summary>SHA-256 of the canonical request (doctor, service, start).</summary>
    public byte[] RequestFingerprint { get; private set; } = [];

    public Guid VerificationProofId { get; private set; }

    public Guid PatientId { get; private set; }

    public Guid AppointmentId { get; private set; }

    public int ResponseStatusCode { get; private set; }

    /// <summary>Exact JSON receipt returned on first commit (no PII beyond ids and the reference).</summary>
    public string ResponseBody { get; private set; } = string.Empty;

    public DateTime CreatedAtUtc { get; private set; }

    public DateTime ExpiresAtUtc { get; private set; }
}

/// <summary>
/// Transactional outbox row (Booking-owned). Written in the booking transaction; dispatched later by
/// <c>OutboxDispatcher</c> with leases, bounded exponential backoff and a terminal <c>failed</c> state.
/// Delivery is at-least-once: the payload carries a stable message id for provider-side de-duplication.
/// </summary>
internal sealed class OutboxMessage
{
    public const string AppointmentConfirmedType = "booking.appointment_confirmed.v1";

    private OutboxMessage()
    {
    }

    public OutboxMessage(Guid id, string type, string deduplicationKey, string payload, DateTime occurredAtUtc)
    {
        Id = id;
        Type = type;
        DeduplicationKey = deduplicationKey;
        Payload = payload;
        OccurredAtUtc = occurredAtUtc;
        Status = OutboxStatus.Pending;
        NextAttemptAtUtc = occurredAtUtc;
    }

    public Guid Id { get; private set; }

    public string Type { get; private set; } = string.Empty;

    /// <summary>Unique per business event (e.g. "appointment_confirmed:{appointmentId}"): one event per appointment.</summary>
    public string DeduplicationKey { get; private set; } = string.Empty;

    /// <summary>JSON, ids and reference only: never name, phone or OTP.</summary>
    public string Payload { get; private set; } = string.Empty;

    public DateTime OccurredAtUtc { get; private set; }

    public OutboxStatus Status { get; private set; }

    public int Attempts { get; private set; }

    public DateTime NextAttemptAtUtc { get; private set; }

    public DateTime? LockedUntilUtc { get; private set; }

    public string? LockedBy { get; private set; }

    /// <summary>Exception type only (messages may contain PII).</summary>
    public string? LastError { get; private set; }

    public DateTime? ProcessedAtUtc { get; private set; }
}

internal enum OutboxStatus
{
    Pending = 1,
    Processing = 2,
    Sent = 3,
    Failed = 4,
}
