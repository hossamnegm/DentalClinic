# DentalClinic — MVP Product Requirements (draft)

## Product goal
A public Arabic-first dental clinic website with self-service online booking and a private receptionist/clinic administration portal. A patient booking is confirmed automatically once the server commits it; no receptionist approval step.

## Confirmed scope
- Exactly one active doctor initially, designed to support multiple doctors later.
- Services have configurable appointment durations and optional buffer times.
- Patients can browse services, choose a date/time, verify their phone, and book without a password.
- The public calendar displays available slots derived from working hours, exceptions and bookings.
- Admins can configure services, doctor schedules, time blocks, appointments and cancellations.
- Patients receive a booking reference and confirmation once the database transaction succeeds.
- Arabic RTL and mobile-responsive patient experience. English may be added without redesign.

## MVP capabilities
1. Clinic configuration: doctor, services, doctor-service eligibility, weekly schedules, breaks and days off.
2. Availability: calculate real slots from working hours, exceptions, active blocks and all active reservations.
3. Booking: verify patient phone, revalidate slot atomically, confirm booking, issue reference and enqueue notification event.
4. Patient self-service (owner-approved, DEC-022): booking reference + phone + OTP shows that one booking; cancellation of
   a confirmed appointment at least 6 hours before its start; no patient rescheduling; cancellation notification recorded
   in the outbox, not sent until a messaging provider is approved; verification never creates or renames a patient.
5. Admin: appointment calendar, list/filter, schedule management, manual blocks, check-in and appointment status updates.
6. Notifications: transactional outbox with a replaceable SMS/WhatsApp provider; external provider selection pending.
7. Staff Booking (owner-approved, DEC-023, MVP-010): `clinic_admin` staff create confirmed appointments with a mandatory
   patient name and E.164 mobile phone; the staff session replaces the OTP; an existing patient (same phone) is reused
   without renaming; the normal slot, occupancy, versioning, idempotency and audit rules apply, with no override or
   walk-in exception; the confirmation is recorded in the outbox and not sent until a provider is approved. The
   receptionist role and any other Staff Booking policy remain open.
8. Booking settings (owner-approved, DEC-024, MVP-012): the clinic booking policy is stored in the database and edited by
   `clinic_admin` at `/admin/booking-settings`: slot grid (default 15 minutes), minimum lead time (default 60 minutes) and
   booking horizon (default 30 days, last day inclusive); clinic time zone `Africa/Cairo` shown read-only. Changes apply
   to new bookings and reschedules only, are versioned (stale saves refused) and audited. Per-service duration and the
   10-minute buffer stay in service administration.

## Non-goals for first release
Medical records, prescriptions, payments, inventory, multi-clinic tenancy, loyalty, and native apps.

## MVP acceptance criteria
- Two simultaneous requests for overlapping periods on the same doctor cannot both succeed.
- Two different doctors can have overlapping times once an additional doctor is added.
- Time slots must fit the entire service duration plus any configured buffer.
- Past/closed/holiday/break slots cannot be booked even with a stale browser view.
- A cancellation restores availability atomically while keeping audit history.
- Retrying the same booking idempotency key and payload cannot create another appointment.
- If notification delivery fails, a committed booking remains confirmed; notification can retry.
- Admin APIs require authorization; patient-facing endpoints protect patient data.

## Explicitly unresolved product decisions
- Resolved in Issue #26 (DEC-024): clinic time zone `Africa/Cairo`; appointment grid, minimum lead time and booking
  horizon with the editable defaults 15 / 60 / 30. Clinic location details remain public-website content.
- Staff cancellation policy, late arrival grace period and no-show policy (patient online cancellation: DEC-022).
- Actual services, durations, price list, working hours, breaks and holidays.
- Phone verification and notification vendors, quotas and message content.
- Admin roles and operational reporting requirements.
No implementing agent may invent these as permanent business policy; use named configuration defaults where needed and document them.
