using DentalClinic.Modules.Notifications.Contracts;

namespace DentalClinic.Modules.Notifications.Transports;

/// <summary>
/// Registered whenever no approved provider is configured (always, outside opted-in Development).
/// Reports not configured and refuses to send: never a silent no-op that would pretend delivery.
/// </summary>
internal sealed class UnconfiguredOtpSender : IOtpSender
{
    public bool IsConfigured => false;

    public Task SendAsync(OtpMessage message, CancellationToken cancellationToken) =>
        throw new NotificationUnavailableException("No OTP provider is configured.");
}

/// <inheritdoc cref="UnconfiguredOtpSender"/>
internal sealed class UnconfiguredAppointmentNotificationSender : IAppointmentNotificationSender
{
    public bool IsConfigured => false;

    public Task SendConfirmationAsync(AppointmentConfirmedNotification notification, CancellationToken cancellationToken) =>
        throw new NotificationUnavailableException("No notification provider is configured.");
}
