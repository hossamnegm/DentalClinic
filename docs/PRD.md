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
9. Clinic data setup (owner-approved, DEC-025, MVP-013): the real bookable catalog (one doctor, eight services with
   durations and a 10-minute buffer, NULL prices, Sunday–Thursday 16:00–22:00, no recurring break) is recorded in
   [CLINIC_PROFILE.md](CLINIC_PROFILE.md) and provisioned by an owner-run, previewed, idempotent command. Identity,
   contact and address facts are recorded there and published by item 12.
10. Appointment operations (owner-approved, DEC-026, MVP-014): staff record a No-show manually from 15 minutes after
   the scheduled start (terminal; the reserved time is not released; never automatic), and may make an audited
   same-day immediate booking inside the minimum lead time with a mandatory reason, which bypasses only the lead time.
11. Reports (owner-approved limited definitions, DEC-027, MVP-015): `/admin/reports` shows exact current-status counts
   (total, completed, cancelled, no-show; plus confirmed, checked-in, in-progress) of the appointments whose current
   scheduled clinic-local date is in an inclusive date range; the dashboard shows today's exact summary. No revenue,
   exports or charts.
12. Public website (DEC-028, MVP-016): Arabic-first home, doctor, services (from the public catalog API only),
   contact and privacy-draft pages with the approved identity and contact facts, search metadata and build-time
   prerendering of the static pages. Online booking messaging follows the server (fail closed) and always offers the
   booking phone. No marketing claims, photographs or prices.

## Non-goals for first release
Medical records, prescriptions, payments, inventory, multi-clinic tenancy, loyalty, and native apps.

## Scope expansion after the MVP: Electronic Dental Health Record (Issue #37, DEC-029)

The owner has requested a dentist-authored Electronic Dental Health Record (EDHR) as a scope expansion after the MVP.
The non-goals above ("Medical records, prescriptions") stay true for the first release as delivered through MVP-016;
this section expands the product scope beyond it.

| Item | Status |
|---|---|
| Goals: patient directory and profile, family-safe identity and migration, medical history, encounters, odontogram and periodontal chart, images and documents, treatment plans, prescriptions, timeline, consents, follow-ups and legacy-import design | **Owner-approved as goals** (Issue #37) |
| EDHR-001: requirements and architecture documents only | **Owner-approved** (Issue #37); delivered for review |
| Requirements detail, identity model, roles, data model, security and UX design ([edhr/](edhr/REQUIREMENTS.md)) | **Proposed**; not approved |
| Clinical conventions, legal texts, retention, storage and other providers ([edhr/OPEN_DECISIONS.md](edhr/OPEN_DECISIONS.md)) | **Open** (owner, dentist, legal) |
| Implementation ([edhr/IMPLEMENTATION_ROADMAP.md](edhr/IMPLEMENTATION_ROADMAP.md)) | 002A merged (Issue #39); 002B owner-approved for implementation (Issue #41, DEC-031), production and activation **not** approved; later items **not approved, not started** |

Still outside scope: payments, billing and accounting, inventory, multi-clinic tenancy, a public clinical portal,
automated diagnosis or dosing, and native apps. Existing booking, patient self-service, staff booking, calendar and
fail-closed OTP behaviour must be preserved; any proposed change to them is listed in
[edhr/IDENTITY_AND_MIGRATION.md](edhr/IDENTITY_AND_MIGRATION.md#9-compatibility-and-regression-matrix) and needs
owner approval.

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
  horizon with the editable defaults 15 / 60 / 30. Clinic location details are public-website content (DEC-028).
- Resolved in Issue #30 (DEC-026): late-arrival grace 15 minutes and a manual, staff-only No-show that keeps the time
  reserved; staff immediate booking inside the lead time with a reason. Still open: staff cancellation policy, fees and
  penalties (none in V1).
- Resolved in Issue #28 (DEC-025): actual doctor, services, durations, buffers, working hours and "no recurring break"
  (CLINIC_PROFILE.md). Still open: the price list and its display (prices stay NULL and hidden), holidays (staff add
  closures/blocks), marketing copy and media.
- Open after Issue #34 (DEC-028): owner and legal approval of the privacy notice, the final logo and photography, the
  production domain and static hosting.
- Phone verification and notification vendors, quotas and message content.
- Admin roles and operational reporting requirements.
No implementing agent may invent these as permanent business policy; use named configuration defaults where needed and document them.
