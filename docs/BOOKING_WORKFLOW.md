# Booking workflow contract (draft)

## Create a booking
1. Public API lists active bookable services and eligible doctors. With one doctor, the UI may omit doctor selection, but the API must still resolve and persist DoctorId.
2. Patient selects service/date. GET availability computes candidate intervals using clinic-local working-hours and exception schedules, active blocks, occupied calendar entries and configured service duration/buffer.
3. Patient enters name and phone and completes a time-limited OTP challenge. An OTP challenge is not a reservation or slot hold.
4. Patient POSTs DoctorId, ServiceId, chosen StartAt, verified patient proof and Idempotency-Key.
5. Backend validates service/doctor eligibility, time zone conversion, lead time/window policy, schedule fit, blocks, identity and appointment duration.
6. Backend atomically creates the occupied calendar entry, Confirmed appointment and Outbox notification event.
7. PostgreSQL exclusion constraint rejects any same-doctor active interval overlap, including racing requests. Map this case to HTTP 409 with a stable error code.
8. Return 201 Created, booking reference and appointment information on success; return the same result on exact idempotent replay.
9. Background worker sends confirmation/reminders. Notification failure never rolls back a committed booking.

## Staff booking (MVP-010, DEC-023)
1. Signed-in staff choose doctor, eligible service, clinic-local date and a time from the same public availability.
2. Staff enter the mandatory patient name and E.164 mobile phone; no OTP is sent.
3. The server, in ONE transaction, locks (staff, key) and the doctor's schedule (shared), revalidates the slot with a fresh
   clock and the configured policy, registers or reuses the patient (an existing name is never changed), inserts the
   calendar entry (exclusion constraint), the confirmed appointment (source staff, real staff id, no proof), the
   append-only staff booking record and the confirmation outbox event, then commits — or nothing at all.
4. Exact retries replay the receipt; the same key with a different request is a conflict.

## Booking policy (MVP-012, DEC-024)
- The grid, minimum lead time, booking horizon and clinic time zone are ONE database row (`booking.booking_policy`), read
  fresh by every consumer; `clinic_admin` edits the three numbers at `/admin/booking-settings`
  (`GET`/`PUT /api/admin/booking-settings`, `expectedVersion`, 412 on a stale version, audited). The zone is read-only.
- Window: clinic-local today … today + horizon, both inclusive. Grid: candidate starts from each permitted segment's
  start. Lead time: start ≥ server UTC now + lead minutes (fresh clock per attempt).
- Lock protocol `booking:policy`: patient booking, staff booking and reschedule take it SHARED as their first lock and read
  the policy after it; the admin update takes it EXCLUSIVE. A booking command never commits against values older than
  an edit that committed before it; previews may lag briefly and are always revalidated.
- New values apply to new bookings and reschedules only. Existing appointments are never cancelled, moved, freed or
  changed by a policy edit.

## Occupancy model
The occupied time interval is [start, end), where end includes service duration and configured buffer after the service. A subsequent booking may begin at end. Active manual blocks also occupy the doctor's calendar.

## State machine
Confirmed -> CheckedIn -> InProgress -> Completed.
Alternative terminal states from appropriate prior states: Cancelled (Confirmed, CheckedIn) or NoShow (Confirmed only,
staff-recorded at or after start + 15 minutes, DEC-026). NoShow keeps the calendar interval occupied; Cancelled frees it.
Rescheduling is an audited transaction updating reservation interval, not necessarily a terminal status.

## Staff immediate booking (DEC-026)
Same-day staff bookings may bypass ONLY the minimum lead time, with a mandatory administrative reason: the start must be
a valid grid start strictly after the server's now, inside working hours and free of closures, blocks and occupancy.
Patient bookings and normal staff bookings always enforce the lead time.

## Cancel and reschedule
- Verify patient ownership or admin authority.
- Apply clinic-configured policy and record who acted, when, and reason.
- Cancel: set appointment to Cancelled and deactivate its calendar entry in one transaction; retain historical records.
- Reschedule: validate and replace/move occupancy atomically; never release the old slot permanently unless the new slot can be acquired and committed.
- Emit domain/outbox events for notifications after commit.

## API sketch (subject to feature PR design)
GET /api/services
GET /api/availability?doctorId=&serviceId=&date=
POST /api/otp/send
POST /api/otp/verify
POST /api/appointments
POST /api/otp/verify-management        (MVP-009: proof for one booking reference)
POST /api/manage-booking/lookup         (reference + proof in the body)
POST /api/manage-booking/cancel         (reference + proof + expectedVersion, Idempotency-Key)
GET /api/admin/appointments
POST /api/admin/appointments              (MVP-010 staff booking, Idempotency-Key)
PUT /api/admin/doctors/{id}/working-hours
POST /api/admin/calendar/blocks
GET /api/admin/booking-settings            (MVP-012)
PUT /api/admin/booking-settings            (MVP-012, expectedVersion; 412 when stale)

## Response semantics
- 201 successful create
- 200 exact idempotency replay
- 400 invalid input
- 401/403 unauthorized (as appropriate)
- 409 slot already occupied, conflicting idempotency key or invalid state transition (distinct machine-readable codes)
- 422 business rule prevents booking
- 429 OTP/rate-limit abuse

All APIs must protect sensitive patient details from unauthenticated reference-guessing.
