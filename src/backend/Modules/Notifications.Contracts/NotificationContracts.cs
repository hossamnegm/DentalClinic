namespace DentalClinic.Modules.Notifications.Contracts;

/// <summary>
/// Delivers one-time verification codes. Implemented by the Notifications module. No real SMS or WhatsApp
/// provider is approved yet, so production registers an unconfigured sender that reports
/// <see cref="IsConfigured"/> = false and refuses to send (callers fail closed; it is never a silent no-op).
/// </summary>
public interface IOtpSender
{
    bool IsConfigured { get; }

    /// <summary>Sends the code. Throws <see cref="NotificationUnavailableException"/> when not configured.</summary>
    Task SendAsync(OtpMessage message, CancellationToken cancellationToken);
}

/// <summary>A code to deliver. Its <see cref="ToString"/> never prints the phone or the code.</summary>
public sealed record OtpMessage(Guid ChallengeId, string PhoneE164, string Code, DateTime ExpiresAtUtc)
{
    public override string ToString() => $"OtpMessage {{ ChallengeId = {ChallengeId} }}";
}

/// <summary>
/// Delivers booking notifications to patients. Called by the Booking outbox dispatcher, possibly more than
/// once for the same message (at-least-once): implementations must use <see cref="AppointmentConfirmedNotification.MessageId"/>
/// as the provider idempotency key where the provider supports one.
/// </summary>
public interface IAppointmentNotificationSender
{
    bool IsConfigured { get; }

    /// <summary>
    /// Throws on failure (the dispatcher retries with backoff). Throws <see cref="NotificationUnavailableException"/> when
    /// not configured. Implementations resolve the recipient NOW (payloads hold no phone) and throw
    /// <see cref="NotificationRecipientUnavailableException"/> when there is none; they never cache or reuse a number.
    /// </summary>
    Task SendConfirmationAsync(AppointmentConfirmedNotification notification, CancellationToken cancellationToken);
}

/// <summary>Integration event payload. Ids and the public booking reference only: no name, phone or OTP.</summary>
public sealed record AppointmentConfirmedNotification(
    Guid MessageId,
    Guid AppointmentId,
    string Reference,
    Guid PatientId,
    Guid DoctorId,
    Guid ServiceId,
    DateTime StartAtUtc,
    string TimeZoneId);

/// <summary>
/// EDHR-002B: the record has no current eligible contact when the message is dispatched. Not a delivery failure: the
/// dispatcher defers the message without consuming an attempt.
/// </summary>
public sealed class NotificationRecipientUnavailableException() : Exception("The record has no current contact for this notification.");

/// <summary>No approved provider is configured for this kind of message.</summary>
public sealed class NotificationUnavailableException(string message) : Exception(message);
