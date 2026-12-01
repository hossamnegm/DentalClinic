using System.Collections.Concurrent;
using DentalClinic.Modules.Notifications.Contracts;
using DentalClinic.Modules.Patients.Contracts;

namespace DentalClinic.Modules.Notifications.Transports;

/// <summary>
/// LOCAL DEVELOPMENT ONLY. In-memory stand-in for an SMS/WhatsApp provider so the booking journey can be
/// exercised without sending anything. Registered only when the environment is Development AND
/// <c>Notifications:DevelopmentTransport:Enabled</c> is true (see <see cref="NotificationsModule"/>).
/// Nothing leaves the process, nothing is logged, and state is lost on restart.
/// </summary>
public sealed class DevelopmentMessageInbox
{
    private const int MaxConfirmations = 200;
    private readonly ConcurrentDictionary<string, OtpMessage> latestCodeByPhone = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<DeliveredConfirmation> confirmations = new();

    /// <summary>The most recent code sent to <paramref name="phoneE164"/>, if it has not expired.</summary>
    public OtpMessage? LatestCode(string phoneE164, DateTime nowUtc) =>
        latestCodeByPhone.TryGetValue(phoneE164, out var message) && message.ExpiresAtUtc > nowUtc ? message : null;

    public IReadOnlyList<DeliveredConfirmation> Confirmations => [.. confirmations];

    internal void Record(OtpMessage message) => latestCodeByPhone[message.PhoneE164] = message;

    internal void Record(DeliveredConfirmation confirmation)
    {
        confirmations.Enqueue(confirmation);
        while (confirmations.Count > MaxConfirmations && confirmations.TryDequeue(out _))
        {
        }
    }
}

/// <summary>What the development sink "delivered": ids, reference and a masked phone only.</summary>
public sealed record DeliveredConfirmation(Guid MessageId, string Reference, Guid PatientId, string MaskedPhone, DateTime DeliveredAtUtc);

internal sealed class DevelopmentOtpSender(DevelopmentMessageInbox inbox) : IOtpSender
{
    public bool IsConfigured => true;

    public Task SendAsync(OtpMessage message, CancellationToken cancellationToken)
    {
        inbox.Record(message);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Resolves the patient's contact through the Patients contract (as a real provider would need to) and records
/// a masked delivery. Proves the outbox → Notifications path end to end without a vendor.
/// </summary>
internal sealed class DevelopmentAppointmentNotificationSink(
    DevelopmentMessageInbox inbox, IPatientContactReader contacts, TimeProvider clock) : IAppointmentNotificationSender
{
    public bool IsConfigured => true;

    public async Task SendConfirmationAsync(AppointmentConfirmedNotification notification, CancellationToken cancellationToken)
    {
        var contact = await contacts.GetContactAsync(notification.PatientId, cancellationToken)
            ?? throw new InvalidOperationException("Patient contact not found.");
        var phone = contact.PhoneE164 ?? throw new NotificationRecipientUnavailableException();
        inbox.Record(new DeliveredConfirmation(
            notification.MessageId, notification.Reference, notification.PatientId, Mask(phone), clock.GetUtcNow().UtcDateTime));
    }

    private static string Mask(string phone) => phone.Length <= 4 ? "****" : new string('*', phone.Length - 4) + phone[^4..];
}
