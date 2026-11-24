# Notifications module

**Owns:** messaging transports, meaning OTP codes and patient notifications (see [docs/ARCHITECTURE.md](../../../../docs/ARCHITECTURE.md#module-boundaries)).

**Status (MVP-004):** no real provider is approved, so **nothing is actually sent**.

## Contracts (`DentalClinic.Modules.Notifications.Contracts`)
- **`IOtpSender`:** used by Patients.
- **`IAppointmentNotificationSender`:** used by the Booking outbox dispatcher.
  - Delivery is **at-least-once**. A provider must use `AppointmentConfirmedNotification.MessageId` as its
    idempotency key where it supports one.
  - Payloads carry ids and the booking reference only. The phone number is looked up at dispatch time through
    `IPatientContactReader` (Patients.Contracts).

Both report `IsConfigured`. Callers fail closed when it is false.

## Transports
| Environment | Registered transports | Behaviour |
| --- | --- | --- |
| Any environment except Development + opt-in (**production today**) | `UnconfiguredOtpSender`, `UnconfiguredAppointmentNotificationSender` | `IsConfigured = false`; sending throws. This is never a silent no-op. OTP returns 503, booking returns 503 and outbox messages stay `pending`. |
| `Development` **and** `Notifications:DevelopmentTransport:Enabled=true` | `DevelopmentOtpSender`, `DevelopmentAppointmentNotificationSink` → `DevelopmentMessageInbox` (in memory) | Nothing leaves the process and nothing is logged. Confirmations are recorded with a masked phone. |

**The opt-in is never committed.** Set it per machine:

- Bash: `export Notifications__DevelopmentTransport__Enabled=true`
- PowerShell: `$env:Notifications__DevelopmentTransport__Enabled = "true"`

## Development OTP inbox (local only)
`POST /dev/otp-inbox/latest` with body `{"phone":"+<E.164>"}` returns the latest unexpired code for that phone.

- It is **mapped only** in Development with the opt-in.
- It lives outside `/api`, so the Angular dev proxy does not forward it.
- It takes the phone in the body, never the URL.
- It answers **loopback clients only** (403 `dev.loopback_only` otherwise).

Tests prove it is absent in Production and Staging, and in Development without the opt-in.

## Deferred
- **Provider selection:** SMS or WhatsApp, quotas and message content (PRD unresolved), plus delivery receipts.
- **Notification types:** reminders and other notification types.
