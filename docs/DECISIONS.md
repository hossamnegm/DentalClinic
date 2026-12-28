# Architecture decision log (initial)

DEC-001 — Booking confirmation: automatic on successful transactional commit; no human approval step. Approved by owner.

DEC-002 — Doctor cardinality: one currently, schema and API must support more later. Approved by owner.

DEC-003 — Backend/UI: ASP.NET Core + Angular. Approved by owner.

DEC-004 — Persistence: PostgreSQL + EF Core (Npgsql provider), chosen for the overlapping-interval exclusion constraint. **Approved** by architect review of PR #5 (2026-11-23).

DEC-005 — Deployment style: modular monolith with vertical slices. **Approved** by architect review of PR #5 (2026-11-23).

DEC-006 — PR policy: Claude implements; automated review plus architect oversight; owner must authorize merge. Approved process.

DEC-007 — Authentication: OTP for patient booking, separate authenticated admin access. Proposed; provider and policy pending. Until it is implemented, the admin portal must not expose any admin data or endpoints. Backend authorization and a frontend route guard are both required first.

DEC-008 — Timezone: clinic-local hours with UTC booking instants. Africa/Cairo is provisional. **The clinic timezone remains unconfirmed until the clinic's location is established** (architect review of PR #5, 2026-11-23). Do not hard-code it as permanent policy.

DEC-009 — No production payment, medical records or multi-clinic SaaS in MVP. Proposed MVP scope, confirm client requirements.

DEC-010 — Public page rendering: use build-time static **prerendering** for real public (SEO) pages, introduced by the first feature that adds real public content. Do not use Node SSR for the placeholder bootstrap. Booking and admin areas stay client-side rendered. Static hosting must provide an SPA route fallback. Approved by architect review of PR #5 (2026-11-23).

DEC-011 — Database naming: PostgreSQL `snake_case` for tables, columns, indexes and constraints, starting with the first migration. Approved by architect review of PR #5 (2026-11-23).

DEC-012 — Locale and number formatting: Arabic-first with `ar-EG` provisionally, pending the same location confirmation as DEC-008. Phone numbers, appointment times and booking references use **Latin digits**. Telephone numbers are stored normalized as E.164 and displayed left-to-right. Approved by architect review of PR #5 (2026-11-23).

DEC-013 — API error contract: RFC 9457 ProblemDetails with a stable, non-localized `code` extension using `domain.snake_case` values (e.g. `booking.slot_unavailable`). Feature PRs add contract tests that pin status code and `code` together. Approved by architect review of PR #5 (2026-11-23).

DEC-014 — Verification while GitHub Actions is unavailable: GitHub Actions is blocked by an account billing restriction. Until it is restored, PRs are verified by **local** builds and tests. Each PR reports the commit SHA, exact commands, sanitized outputs and tool versions. CI status is reported as **NOT RUN**, never as passed. The repository owner retains merge approval. Temporary; recorded at the architect's request in the PR #5 review (2026-11-23).

DEC-015 — Cross-module reads through owner-defined contracts projects. Each module may publish a `DentalClinic.Modules.<Owner>.Contracts` project containing only interfaces, records and enums. It has no project or package references and contains no entities or persistence. The owning module implements and registers the contract through DI. Other modules may reference contracts projects only, never another module's implementation or tables, and `ModuleBoundaryTests` enforces this. The first contract is `IClinicScheduleReader` (Clinic → Booking, Issue #10). **Proposed** in the MVP-003 PR; pending architect and owner approval.

DEC-016 — Availability policy and DST handling. The clinic time zone (IANA id), slot grid increment, minimum lead time and maximum days ahead are explicit `Booking:Availability` settings with bounds and **no code defaults**. Production fails closed (HTTP 503 `booking.availability_not_configured`) until they are set. `appsettings.Development.json` holds provisional local-only placeholders: `Africa/Cairo`, 15, 60 and 30. These are not approved policy. DST: candidates whose local start is non-existent or ambiguous, or whose occupied interval spans an offset change, are not offered. Candidate starts begin at each permitted segment's start. **Proposed** in the MVP-003 PR; the policy values and the grid-anchoring rule await owner decisions (PRD "unresolved product decisions", DEC-008). **The storage part is superseded by DEC-024 (MVP-012):** the four values now live in the database (`booking.booking_policy`), not in `Booking:Availability`; the bounds, the fail-closed rule and the DST/grid rules above are unchanged.

DEC-017 — Patient verification and booking transaction design (MVP-004).

- **OTP:** 6 random digits, stored as **HMAC-SHA256 keyed by a server-side secret**. The secret lives outside the
  database and Git; challenges record their key id, and rotation is supported. A missing key fails closed.
  Comparison is constant-time and attempts are counted under a row lock. Cooldown and hourly limits are checked
  under a per-phone advisory lock. (Revised after architect review: the earlier salted SHA-256 was brute-forceable
  from a database copy.)
- **Proof:** a 256-bit bearer token, stored hashed, with a short lifetime. A proof books one appointment, enforced
  by a unique `appointments.verification_proof_id`.
- **Booking transaction:** calendar entry, appointment, idempotency record and outbox event are written in one
  PostgreSQL transaction. **All validation runs inside each commit attempt**, after the idempotency-key lock and
  a shared per-doctor schedule lock, with a fresh clock, policy, proof and schedule. Schedule writers must take
  that lock exclusively (`ClinicScheduleLock`). The exclusion constraint is the final arbiter.
- **Errors:** 23P01 is a slot conflict (409). 40P01 retries the whole transaction, bounded; after that it is 409
  only if a conflict is confirmed, otherwise 503.
- **Idempotency:** a replay requires the same fingerprint and the same proof. Within the receipt retention
  window an authentic but **expired** proof may replay only that identical committed request; it never authorizes
  anything new.
- **Outbox:** at-least-once delivery, with leases, `SKIP LOCKED`, exponential backoff and a dead letter.
- **Fail closed:** production stays unavailable until an approved provider and policies exist. A Development-only,
  explicitly opted-in, loopback-restricted test transport is the only way to exercise the flow.

**Proposed** in the MVP-004 PR; pending architect and owner approval. The provider choice and all policy values
remain owner decisions.

DEC-018 — Admin authentication, sessions and read-only staff appointments (MVP-005). Implements the admin half of
DEC-007.

- **Accounts:** IdentityAccess owns `identity_access.staff_accounts`, `staff_sessions` and `security_audit_events`.
  There is no registration endpoint, no seed and no default credential. Accounts are created, reset, disabled,
  enabled and signed out everywhere **only** by the owner-run CLI
  (`dotnet run --project src/backend/DentalClinic.Api -- admin <command> --username <u>`). The CLI reads the password
  without echo, applies a strong-password rule and asks for confirmation. It is idempotent and duplicate-safe (unique
  index).
- **Role:** one **provisional** role, `clinic_admin` (DB CHECK). There is no role-assignment API or command. The
  staff role model (receptionist, doctor, …) and its permissions are an **owner decision still pending**.
- **Passwords:** ASP.NET Core Identity `PasswordHasher` (PBKDF2-HMAC-SHA512, at least 210,000 iterations,
  configurable upward; weaker hashes are upgraded on login). It is in the shared framework, so there is no new package.
- **Login:** `POST /api/admin/auth/login`. The account row is locked (`FOR UPDATE`) for the whole attempt, so
  parallel guesses are serialized. After `MaxFailedAttempts` failures the account locks for `LockoutMinutes`.
  Unknown users run a dummy hash. Every failure (unknown, wrong password, locked, disabled) returns **one** generic
  `401 auth.invalid_credentials`. A per-client fixed-window rate limit (`429 rate_limit.exceeded`) also applies.
- **Sessions:** cookie `__Host-DentalClinic.Admin` (HttpOnly, Secure, SameSite=Strict, Path=/, no Domain, browser
  session; encrypted by ASP.NET Core Data Protection). It carries a random 256-bit token whose **SHA-256** is the
  server-side session row. Every request re-validates the session in the database: not revoked, inside the idle
  timeout and absolute lifetime, account active, role and security stamp unchanged. Logout, password reset, disable
  and `revoke-sessions` therefore take effect on the **next request**, not at cookie expiry. No token is ever
  exposed to JavaScript or stored in the browser.
- **CSRF:** every state-changing `/api/admin` request, **including login and logout**, needs both:
  - a same-origin `Origin` / `Sec-Fetch-Site` (`403 auth.csrf_origin_rejected`);
  - an ASP.NET Core antiforgery token in `X-CSRF-TOKEN`, bound to its HttpOnly `__Host-` cookie and to the current
    identity (`403 auth.csrf_token_invalid`).

  The token is fetched from `GET /api/admin/auth/csrf`, kept in memory only and fetched again after login.
  SameSite is defence in depth, not the control. There is no CORS configuration at all.
- **Authorization:** default-deny. The host maps every admin endpoint onto one `/api/admin` group that requires the
  `clinic_admin` policy. Only `auth/csrf` and `auth/login` opt out, and a test enumerates every route to enforce
  this. All `/api/admin` responses are `Cache-Control: no-store`. Unauthenticated callers get
  `401 auth.unauthenticated`; plain-HTTP requests get `400 auth.https_required`. Patient OTP proofs are a different
  mechanism and never authenticate an admin.
- **Staff appointments (read-only):** `GET /api/admin/appointments` and `GET /api/admin/appointments/{reference}`.
  - Booking owns the query.
  - **Range:** clinic-local inclusive dates, defaulting to clinic today … +6, at most 31 days, converted DST-safely
    to UTC instants.
  - **Filters:** doctor, status, reference.
  - **Paging:** keyset by `(start_at_utc, id)`, `limit` 1–100.
  - **Labels and contacts:** one batched `IClinicDirectory` call and one batched `IPatientContactReader` call per
    page. There is no N+1 and no cross-schema join.
  - **End times:** the response separates `appointmentEndLocal` (treatment end) from `occupiedUntilUtc` (the
    calendar end, which includes the buffer).
  - **Fail-closed:** a missing clinic time zone returns `503 admin.clinic_timezone_not_configured`.
  - **No admin mutations exist yet.**
- **Settings:** `IdentityAccess:AdminAuth`, all bounded:

  | Setting | Default | Bounds |
  |---|---|---|
  | `IdleTimeoutMinutes` | 30 | 5–240 |
  | `AbsoluteLifetimeHours` | 8 | 1–24 |
  | `MaxFailedAttempts` | 5 | 3–20 |
  | `LockoutMinutes` | 15 | 1–1440 |
  | `LoginRequestsPerMinutePerClient` | 10 | 1–120 |
  | `PasswordHashIterations` | 210,000 | 210,000–2,000,000 |

  Unlike booking policy these are **security defaults, not clinic policy**: conservative so production is safe
  without configuration, and adjustable by the owner.
- **Deployment prerequisites (not chosen here):**
  - HTTPS end to end as seen by the app.
  - Behind a TLS-terminating proxy, configure ASP.NET Core forwarded headers with the proxy's known addresses, so
    scheme, host and client IP are correct; the rate limiter partitions by client IP.
  - A **persistent, protected Data Protection key ring** shared by all instances. Otherwise sessions and
    antiforgery tokens become invalid on restart or scale-out (fail closed: users sign in again).
  - Same-origin hosting of the Angular app and the API (DEC-010).

**Proposed** in the MVP-005 PR; pending architect and owner approval. The role model, session and lockout values,
and the hosting/proxy/key-storage choices remain owner decisions.

DEC-019 — Staff appointment lifecycle: transitions, mutations and concurrency (MVP-006). **Proposed**; the clinic
rules marked below remain owner decisions.

- **States and transitions** (technical matrix, owner review pending):

  | From | Allowed next states |
  |---|---|
  | `confirmed` | `checked_in`, `cancelled` |
  | `checked_in` | `in_progress`, `cancelled` |
  | `in_progress` | `completed` |
  | `completed`, `cancelled` | none (terminal) |

  - Forward-only: no rewinds, no changes after a terminal state. Otherwise `409 booking.invalid_state_transition`.
  - **NoShow is reserved** and not implemented until the owner sets its timing rule. *(Resolved by DEC-026, MVP-014: manual No-show from start + 15 min.)*
  - There is no time rule for check-in or for completing an appointment (e.g. a grace period); that is an owner
    decision.
- **Routes** (host `/api/admin` group: `clinic_admin`, origin + antiforgery, `no-store`):
  - `POST /api/admin/appointments/{reference}/status`
  - `POST /api/admin/appointments/{reference}/cancel` (reason required)
  - `POST /api/admin/appointments/{reference}/reschedule` (reason required)
  - `GET /api/admin/appointments/{reference}/reschedule-options?date=`

  There is no patient self-service action. The staff account comes from the server principal, never the body.
- **Concurrency:**
  - `appointments.version` starts at 1 and every change adds 1.
  - Commands send `expectedVersion`; a mismatch returns `412 booking.appointment_version_mismatch`.
  - One transaction per attempt, with a fixed lock order:
    1. the `(staff, Idempotency-Key)` advisory lock;
    2. for reschedule only, the doctor's shared `ClinicScheduleLock`;
    3. the appointment row (`FOR UPDATE`), then its calendar entry row (`FOR UPDATE`).
  - Validation uses a fresh clock, policy and schedule.
  - Writes are all-or-nothing: appointment, calendar entry, history, outbox event and idempotency record.
  - Errors: 23P01 → `409 booking.slot_unavailable`. 40P01 → bounded whole-transaction retry, then `503`. There is
    no blanket exception → 409.
- **Occupancy:**
  - `checked_in`, `in_progress` and `completed` keep the calendar interval, so capacity is never reopened.
  - Cancellation deactivates it in the same transaction, so a failed cancellation frees nothing.
  - Rescheduling (MVP) applies only to `confirmed` appointments that have not started. It moves the **existing**
    calendar entry and the appointment together and keeps the booked duration and buffer.
  - If the service's current duration or buffer differs from the booking, the result is
    `409 booking.service_duration_changed`. The exclusion constraint remains the final arbiter, and a failed
    reschedule keeps the original slot.
- **Time zone invariant:** `appointments.time_zone_id` is always the clinic zone in which the appointment's
  **current** interval was validated. It is set at booking and replaced by the then-current clinic zone on
  reschedule.
  - Command receipts, outbox events and admin list/detail items (which carry `timeZone`) all use that stored zone,
    so they agree even after the clinic zone setting changes.
  - History rows keep `from_time_zone_id` and `to_time_zone_id`; the original booking zone stays as labeled history.
  - **Calendar contract:** list range filtering uses the currently configured clinic zone. Each item also carries
    `calendarDate`, `calendarStartLocal` and `calendarEndLocal` in that same zone. Calendars and lists group and show
    by these, so every returned item appears in exactly one day, even across midnight after a zone change.
    `startLocal` and `timeZone` remain the stored snapshot.
  - This defines data consistency only; the real clinic zone is still an owner decision (DEC-008).
- **Idempotency:**
  - The `Idempotency-Key` header is required.
  - `booking.admin_operations` is unique on `(staff_account_id, key)`. Each record stores the operation, the
    appointment, a request fingerprint (including `expectedVersion` and the reason) and the result, which holds no
    patient name or phone.
  - An exact replay returns the stored result (`Idempotent-Replayed: true`); a changed payload returns
    `409 booking.idempotency_key_conflict`.
  - Retention defaults to 24 h (`Booking:AdminOperations:IdempotencyRetentionHours`, 1–168) and is purged by the
    outbox worker.
  - Patient booking idempotency records are never touched.
- **History:** `booking.appointment_history` is append-only (a DB trigger rejects UPDATE and DELETE). Each row has:
  - one row per operation (unique `operation_id`) and one per version;
  - the staff account id;
  - previous and new status and interval;
  - the bounded reason (≤ 500 characters; staff text, admin-only, never in events or logs).
- **Events:** `booking.appointment_status_changed.v1`, `booking.appointment_cancelled.v1` and
  `booking.appointment_rescheduled.v1` are written to the outbox. They hold ids and times only, with no PII and no
  reason.
  - The dispatcher claims only the types it can deliver (today: confirmations). The new types stay `pending` with 0
    attempts, never dead-lettered and never reported as sent, until a Notifications contract and policy exist.
- **Migration** `AppointmentLifecycle`:
  - It adds the status values, `version`, both tables and the trigger. It is additive.
  - **Rollback is refused** (no data lost) once any appointment left `confirmed` or any history exists.
- **Unresolved (owner):** NoShow *(resolved by DEC-026)*; check-in grace and time windows; patient cancellation notice, fees and refunds;
  whether in-progress appointments can be cancelled (not allowed here); notification content and delivery for
  staff changes; staff names in the history (only account ids are shown).

DEC-020 — Staff clinic configuration: writer locks, admin operations and booking safety (MVP-007). **Proposed**.

- **Routes:** Clinic-owned routes on the protected `/api/admin` group (`clinic_admin`, origin + antiforgery on every
  write, `no-store`):
  - doctors: create, rename, activate/deactivate;
  - services: create, edit, activate/deactivate;
  - assignments: `PUT`/`DELETE /doctors/{id}/services/{serviceId}`;
  - weekly working hours and dated closures: create, edit, delete;
  - reads: `/doctors`, `/services`, `/doctors/{id}/schedule`.

  There is no public write route, and doctors and services are never deleted.
- **Writer locks:** every write that can change bookability holds the **exclusive** `ClinicScheduleLock` of every
  affected doctor in one transaction, taken in ascending GUID (ordinal text) order. Booking and reschedule hold the
  same lock **shared**, so writers and bookings serialize per doctor.
  - Service writers and assignment writers first take the **service row lock** (`FOR UPDATE`). They then read the
    doctors offering it and lock those doctors.
  - So the affected set cannot change between reading and locking (no TOCTOU), and the global lock order is always
    service row → doctor locks → rows.
- **Booking safety:**
  - These changes are refused with `409 clinic.change_affects_bookings` (count, up to 10 references, earliest start)
    if they would invalidate an upcoming booking. A booking counts while it occupies calendar time: its calendar entry
    is active, which means any status except cancelled, **including completed**, and its interval has not ended.
    These changes are:
    deactivating a doctor or service, unassigning, editing or deleting hours, and adding or editing closures.
  - The impact check uses a narrow Booking-owned read contract (`Booking.Contracts.IFutureAppointmentReader`), called
    under the writer's exclusive locks. Clinic never touches the Booking schema.
  - Fit is evaluated in each booking's stored zone (DEC-019): the interval must lie inside one working window of its
    local weekday, outside closures. Only bookings that fit before the change and would not fit after it count.
  - Staff resolve affected bookings first with the appointment lifecycle UI. **No override workflow exists (owner
    decision).**
- **Service length:** changing duration or buffer never changes booked appointments (snapshots). The response reports
  how many upcoming appointments have a snapshot that **differs from the new values**; exactly those can no longer be
  rescheduled. Bookings that match the new values again (e.g. 30 → 45 → 30) are not counted.
- **Concurrency and idempotency:**
  - Doctors, services, hours and closures carry `version`. Edits, (de)activation and deletes require
    `expectedVersion` → `412 clinic.version_mismatch`.
  - Creates require `Idempotency-Key`, unique per (staff, key) with a request fingerprint, 24 h retention: an exact
    replay returns the stored result, a changed payload returns `409`.
  - Assign and unassign are naturally idempotent.
  - Overlapping hours: `ex_doctor_working_hours_no_overlap` decides (23P01 → `409 clinic.working_hours_overlap`).
  - Overlapping closures of a doctor and date are refused under the doctor's lock (`409 clinic.closure_overlap`).
  - 40P01 retries the whole transaction (3 attempts, then 503).
- **Audit:** `clinic.configuration_audit` is append-only (a trigger rejects UPDATE and DELETE). It records the staff
  id from claims, entity type and id, doctor, change and version, written in the same transaction. It holds no names,
  notes, prices or patient data.
- **Migration** `ClinicAdministration` is additive (version columns, two tables, trigger). Its rollback is refused
  once audit rows exist.
- **Unresolved (owner):** an override workflow for changes that affect bookings; currency and real prices; the real
  clinic time zone (DEC-008); "extra opening" exceptions; staff roles and permissions.

Any change to an approved decision requires an explicit owner decision and an update here.

DEC-021 — Staff manual calendar blocks (MVP-008). **Proposed**.

- **Routes (Booking-owned, protected `/api/admin` group):** `GET /calendar/blocks?from=&to=&doctorId=&includeReleased=`
  (clinic-local inclusive range, default today … +6, at most 31 days, at most 500 items with `truncated`),
  `POST /calendar/blocks` (`Idempotency-Key`), `POST /calendar/blocks/{id}/release` (`expectedVersion`). No public
  write route; public availability only omits the occupied time (no reason, staff id or block id).
- **Model:** a block is a `booking.calendar_entries` row of kind `block` plus `booking.calendar_blocks` metadata (unique
  link to the entry, doctor id, internal reason 1–500 chars single line, entry zone, creating staff id from the session,
  created/released times and staff, `version` 1 → 2). `booking.calendar_block_history` is append-only (trigger), one
  `created` and at most one `released` row per block (unique). A trigger keeps metadata pointing at a `block` entry of
  the same doctor. No cross-schema foreign keys; appointments are never read for writing or changed.
- **Time:** staff enter clinic-local `yyyy-MM-ddTHH:mm` start and exclusive end (end may be a later date). The server
  converts in the **currently configured** clinic zone and refuses local times a DST change skips or repeats
  (`400 booking.invalid_block_request`). Lists project into the configured zone (`calendarDate`, `calendarStartLocal`,
  `calendarEndLocal`); a block appears on every local day it touches.
- **Safety:** one transaction per attempt. The exclusion constraint `ex_calendar_entries_doctor_no_overlap` is the only
  overlap arbiter against occupying appointments (every status except cancelled, including completed), other blocks
  and concurrent inserts: 23P01 → `409 booking.slot_unavailable`. 40P01 → bounded whole-transaction retry (3) → `503`.
  Other errors propagate and roll back everything (no partial entry, metadata or history).
- **Idempotency:** create keys are unique per (staff, key) with a request fingerprint and are kept with the block (no
  expiry): exact replay → `201` + `Idempotent-Replayed` with the block's current state (never re-occupies a released block;
  the admin UI reports a replayed `released` block as released, not as a new block); changed payload → `409`.
  Release locks the block row then its entry; a repeat or concurrent twin of a committed release returns `200`
  replayed without a second history row; other versions → `412 booking.block_version_mismatch`.
- **Rules (technical bounds only):** a block must start after "now" (`422 booking.block_start_in_past`), end after its
  start, span at most 31 days and stay within 2000–2100. A block that has ended is read-only
  (`409 booking.block_not_releasable`); a running block can be released (the remaining time becomes bookable only if
  it is inside working hours). Blocks are not Clinic closures and are not bookings for Clinic's booking-impact checks.
- **Migration** `ManualCalendarBlocks` is additive; rollback is refused once any block exists.
- **Deferred (owner decisions):** any business limit on block length or lead time, staff roles allowed to block,
  notifications about blocks, recurring blocks, and overriding existing reservations (a block never displaces one).

DEC-022 — Patient self-service lookup and cancellation (MVP-009). **Proposed** (implements owner-approved policies).
- **Owner-approved (Issue #22), not reopened here:** identity = booking reference + phone + fresh OTP; only that one
  booking is shown; a patient may cancel only a `confirmed` appointment and only while **at least 6 hours** remain
  before its UTC start (exactly 6 h is allowed; the server clock decides, under the row lock); **no patient
  rescheduling**; cancellations are recorded in the transactional outbox with **no delivery** until a messaging provider
  is approved; management verification **never creates a patient or changes a name**.
- **Owner-approved for a later phase (not implemented): Staff Booking** — receptionist/staff booking requires the
  patient name and an **E.164 mobile phone (mandatory)**; the authenticated staff session replaces the patient OTP; timing,
  occupancy, versioning, idempotency, audit and the normal restrictions still apply. Every other Staff Booking policy
  stays an open owner decision.
- **Verification (Patients):** `POST /api/otp/send` (unchanged) then `POST /api/otp/verify-management`
  `{challengeId, code, bookingReference}`. Same challenge security as booking verification (row lock, expiry, attempt
  limit, keyed MAC, consumed once for either purpose), but read-only towards patients. It issues a separate
  `patients.management_proofs` token (256 random bits, SHA-256 at rest, lifetime = the configured
  `Patients:Otp:ProofLifetimeMinutes`) bound to the SHA-256 of the normalized reference and to the patient that already
  owns the phone (or to none). The answer is identical either way. Booking-creation proofs and management proofs are
  never accepted for each other. Contract `IPatientManagementVerification` (ids only).
- **Lookup and cancel (Booking):** `POST /api/manage-booking/lookup` `{reference, managementToken}` and
  `POST /api/manage-booking/cancel` `{reference, managementToken, expectedVersion}` + `Idempotency-Key`. Anonymous
  routes, but nothing without a valid proof for the same reference and owner; JSON bodies only, `no-store`, the
  `booking` per-client rate limit. Unknown reference, another patient's booking and an unowned phone all answer
  `404 booking.manage_booking_not_found`. The lookup returns reference, status, version, doctor/service names, local
  times, zone, duration, `canCancel` + reason and the deadline; no name, phone, internal ids or staff notes. There is no
  list endpoint.
- **Cancellation transaction:** advisory lock (patient, key) → replay check → appointment `FOR UPDATE` → its calendar
  entry `FOR UPDATE` → fresh clock: proof lifetime, `expectedVersion` (`412`), status (`409
  booking.appointment_already_cancelled` / `booking.patient_cancellation_not_allowed`), 6-hour rule (`422
  booking.cancellation_notice_passed`) → status `cancelled` + entry inactive + history + outbox
  `booking.appointment_cancelled.v1` (`actor: patient`, ids only, stays pending) + `booking.patient_operations` record,
  one commit. 40P01 → bounded whole-attempt retry → `503`. Exact replay → stored `200` + `Idempotent-Replayed` (also
  with an expired, authentic proof); different request with the same key → `409`; one patient cancellation per
  appointment (unique).
- **Audit actor:** `appointment_history.actor` (`staff` | `patient`) and `patient_actor_id`; `staff_account_id` is
  nullable only for patient rows (CHECK: exactly one actor id; patients only cancel). Existing rows become `staff`
  unchanged. The admin timeline shows "by the patient". No staff id is ever fabricated.
- **Migrations:** Patients `PatientManagementProofs` (additive; rollback drops only short-lived proofs, which just
  forces re-verification). Booking `PatientSelfService` (additive; rollback refused once a patient cancellation exists).
- **Still open (owner):** clinic timezone confirmation, NoShow and late-arrival policy *(both resolved later: DEC-024, DEC-026)*, notification content and
  provider, any patient rescheduling, and all other Staff Booking rules.

DEC-023 — Staff booking from the admin portal (MVP-010). **Proposed** (implements owner-approved policies).
- **Owner-approved (Issue #24), not reopened here:** signed-in `clinic_admin` staff create a **confirmed** appointment;
  patient **full name and E.164 mobile phone are both mandatory** (no walk-in exception); **no patient OTP** — the staff
  session (same-origin + antiforgery) authorizes it; an existing patient with the phone is **reused and never renamed**;
  a new phone creates a patient attributed to staff entry (not marked OTP-verified); the creator is server-derived and
  audited; the confirmation event goes to the transactional outbox and is **not delivered** until an approved provider
  exists; all current slot rules apply (eligibility, hours, closures, blocks, duration/buffer, lead time, horizon,
  grid, zone/DST) with **no override, walk-in, urgent or after-hours exception**. No `receptionist` role yet.
- **API:** `POST /api/admin/appointments` (`Idempotency-Key`), body `{patientName, phone, doctorId, serviceId,
  startAtUtc}` (staff id, status, source and patient id are never accepted). `201` receipt / `200` +
  `Idempotent-Replayed`. The admin-only receipt carries the reference, doctor/service labels, the **stored** patient
  name and phone, `patientRegistration` (`created` | `reused`), `enteredNameMatches`, local times in the appointment's
  validated zone, `calendarDate`, `source: staff` and `createdByStaffId`. Errors reuse the booking codes
  (`409 booking.slot_unavailable`, `422 booking.slot_not_bookable` / `date_in_past` / `date_beyond_booking_window` /
  `service_not_offered_by_doctor`, `404 booking.doctor_not_found`, `409 booking.idempotency_key_conflict`,
  `503 booking.availability_not_configured` / `temporarily_unavailable`) plus `400 booking.invalid_staff_booking_request`
  (field names only, values never echoed).
- **One PostgreSQL transaction:** Booking opens it; Patients' `IStaffPatientRegistry` contract joins it (the caller's
  `DbTransaction`, same pooled data source) and writes only `patients.patients` (`INSERT … ON CONFLICT DO NOTHING`, else
  `SELECT … FOR SHARE`). Lock order: (staff, key) advisory → doctor schedule lock SHARED (as public booking) → fresh
  clock/policy/schedule validation → patient row → calendar entry (exclusion constraint = final arbiter, 23P01 → 409) →
  appointment + `staff_bookings` + outbox → commit. Any failure rolls everything back, a new patient included. 40P01 →
  bounded whole-attempt retry, then 409 only if the interval is really occupied, else 503. No OTP configuration is
  needed; a missing availability policy/zone fails closed (503).
- **Schema (additive):** `appointments.source` (`patient` | `staff`, existing rows `patient`) and `created_by_staff_id`;
  `verification_proof_id` is nullable **only** for staff bookings (CHECK `ck_appointments_source`; the unique proof index
  stays). Provenance columns are immutable (trigger). `booking.staff_bookings`: append-only creation audit +
  idempotency (staff, key unique; SHA-256 fingerprint of doctor, service, start, phone and name — no plaintext PII;
  `patient_registration`), checked against its appointment by trigger; a staff appointment cannot commit without it
  (deferred constraint trigger). Kept with the appointment (no expiry). `patients.patients.registered_via` (`otp` |
  `staff`, existing rows `otp`) and `registered_by_staff_id` (CHECK). No fake proof, fake staff id, fake lifecycle row or
  version: `appointment_history` is unchanged.
- **Compatibility:** staff bookings use the normal lifecycle (check-in, cancel, reschedule) and patient self-service
  (reference + phone + OTP, DEC-022). Online booking, its proof rules and its idempotency are unchanged. Admin list/detail
  add `source` and `createdByStaffId`.
- **Migrations:** Booking `StaffBooking` and Patients `StaffPatientRegistration`; rollback is refused once a staff
  booking / staff-entered patient exists.
- **Still open (owner):** the `receptionist` role and its permissions, any walk-in/urgent/override/after-hours policy,
  whether staff may book patients without a mobile phone in the future, notification content and provider, SMS to
  staff-entered (unverified) phones once a provider exists, rate limits for authenticated admin writes (none today),
  and the other pending items (clinic timezone confirmation, NoShow, late arrival).

DEC-024 — Database-backed booking policy edited in the admin portal (MVP-012, Issue #26). **Proposed** (implements owner-approved policies).
- **Owner-approved (Issue #26), not reopened here:** single clinic, time zone **`Africa/Cairo`** shown **read-only**;
  defaults **15-minute grid, 60-minute minimum lead time, 30-day horizon**, adjustable by `clinic_admin` in the UI and
  persisted in PostgreSQL (no code edit or redeploy). Service lengths and the per-service 10-minute buffer stay in
  service administration. New values apply to **new** bookings and future reschedules only; existing appointments keep
  their time, status, duration/buffer snapshots, zone and occupancy. Patient and staff bookings keep the same lead-time
  rule (the staff urgent exception is Phase 2).
- **One source of truth:** `booking.booking_policy`, one row (`id = 1`): `time_zone_id`, `slot_increment_minutes`,
  `minimum_lead_time_minutes`, `maximum_days_ahead`, `version`, `updated_at_utc`, `updated_by_staff_id` (null only for the
  migration baseline, version 1). CHECKs enforce the unchanged technical bounds (grid 5–240, lead 0–10080, horizon 0–90)
  and an IANA-shaped zone. Every consumer reads the row fresh (no cache, no configuration fallback, no process state):
  public availability and window, booking capabilities/readiness, patient booking, staff booking, reschedule options and
  commit, admin calendar list/detail projections and manual blocks. A missing/invalid row or an unreachable database
  fails closed (`503 booking.availability_not_configured`, `503 admin.clinic_timezone_not_configured`, capabilities
  `onlineBooking=false`); nothing falls back to Development placeholders.
- **Superseded configuration:** `Booking:Availability:*` is no longer read. If any of its keys is set (non-empty) the API
  **refuses to start** with an operator message, so an old deployment value is neither silently authoritative nor
  silently ignored. Operator action before rollout: record the current `Booking__Availability__*` values, deploy and
  migrate, compare with `GET /api/admin/booking-settings`, apply any owner-approved difference in the admin UI, remove the
  settings. Changing the clinic zone is not part of this feature (a DB trigger keeps it immutable on UPDATE).
- **Audit:** `booking.booking_policy_history`, append-only (trigger), one row per committed edit: server-derived staff
  id, UTC time, from/to version and from/to values (+ the zone). Written in the same transaction as the update; DB
  triggers refuse an update that does not bump the version by exactly 1, lacks an actor, changes the zone or is not
  committed with its matching audit row (deferred constraint trigger), and an audit row that runs ahead of the policy.
  The row cannot be deleted. No patient, OTP or token data.
- **Admin API** (protected `/api/admin` group: `clinic_admin`, same-origin + antiforgery on the PUT, `no-store`):
  `GET /api/admin/booking-settings` → `{timeZoneId, slotIncrementMinutes, minimumLeadTimeMinutes, maximumDaysAhead,
  version, updatedAtUtc, updatedByStaffId, limits}`. `PUT` body is exactly `{slotIncrementMinutes,
  minimumLeadTimeMinutes, maximumDaysAhead, expectedVersion}` (integers; unknown, missing or duplicate members refused;
  at most 1 KB) → `200 {changed, settings}`. Errors: `400 admin.invalid_booking_settings` (field names only; `413` with the
  same code for an oversized body), `412 admin.booking_settings_version_mismatch`, `503 admin.booking_settings_unavailable`.
  The version is checked after the lock and before the no-op check: an identical save with the current version returns
  `changed: false` without a version bump or audit row; a stale version always gets 412. No Idempotency-Key: after an
  uncertain outcome the client must reload (its old `expectedVersion` would be refused anyway).
- **Lock protocol `booking:policy`** (transaction-scoped advisory lock): booking commands take it **SHARED as the first
  lock of their transaction** and read the policy only after it (READ COMMITTED fresh read); the admin writer takes it
  **EXCLUSIVE** (bounded `lock_timeout` 5 s → 503) and then only the policy row lock and the audit insert. Per path:
  - patient booking: policy (S) → idempotency key → doctor schedule (S) → validation (fresh policy) → calendar entry →
    appointment + idempotency record + outbox → commit;
  - staff booking: policy (S) → (staff, key) → doctor schedule (S) → validation → patient row → calendar entry →
    appointment + staff record + outbox → commit;
  - reschedule: policy (S) → (staff, key) → doctor schedule (S) → appointment row `FOR UPDATE` → calendar entry
    `FOR UPDATE` → validation (fresh policy) → writes → commit. (The policy used to be read after the row locks with no
    lock at all; the lock is now taken first, the read stays where it was. Status changes and cancellations do not read
    the policy and do not take the lock.);
  - admin settings update: policy (X) → policy row `FOR UPDATE` → version check → update + audit → commit.
  A transaction waiting for `booking:policy` holds no other lock, and the writer waits for nothing else, so no waits-for
  cycle can include it. A command that started first commits under the policy it validated (current at its commit); a
  command that starts while an edit is uncommitted waits and validates the new values. No booking validated against
  older values can commit after a newer edit commits. Read-only previews (availability, reschedule options,
  capabilities) do not lock and may briefly show either version; commands always revalidate.
- **Migration:** Booking `BookingSettings` (additive; creates the two tables, triggers and the baseline row
  `Africa/Cairo / 15 / 60 / 30`, version 1, via `INSERT … ON CONFLICT DO NOTHING`). No other row is touched; no
  doctors, services, hours or patients are seeded. Not applied at startup. Rollback drops the two tables while no edit
  is audited and is refused afterwards.
- **UI:** `/admin/booking-settings` (sidebar «إعدادات الحجز»): loads values, version and last update from the API, client
  bounds from the server's `limits`, sends `expectedVersion`; 412 and uncertain outcomes block saving until an explicit
  reload; nothing in browser storage.
- **Deferred:** clinic doctor/service/hours data provisioning, the per-service buffer set-up (existing service UI), the
  staff-only immediate booking exception and No-show grace *(both implemented by DEC-026, MVP-014)*, reports, public brand/content, notification provider, a
  clinic time zone editor, and prelaunch stabilization.

DEC-025 — Owner-approved clinic data and its provisioning (MVP-013, Issue #28). **Proposed** (implements owner-approved facts).
- **Canonical source:** [CLINIC_PROFILE.md](CLINIC_PROFILE.md) records every approved clinic fact with a status (approved /
  awaiting content approval / deferred). Only the bookable part goes into the Clinic database: doctor د. أحمد هاشم, eight
  services (durations 15–90 min, 10-minute buffer each, price NULL), Sunday–Thursday 16:00–22:00, no recurring break.
  Identity, contact, address, map, education and marketing/media stay in the document for the Public Website Completion
  phase (no new Clinic columns, no public UI in this slice). The booking policy stays DEC-024's `Africa/Cairo / 15 / 60 / 30`
  and is read and validated, never written.
- **Provisioning workflow:** an owner-run offline host command, `clinic provision` (same pattern as `admin provision`,
  DEC-018): no HTTP endpoint, no startup seed, no automatic migration. Default is a dry run listing every create / adopt /
  assign / hours change, every conflict, the read-only policy and the slot fit, plus a fingerprint of the change list.
  `--apply --plan <fingerprint> --actor <active clinic_admin username>` re-plans inside ONE transaction under the locks and
  commits only if the fingerprint is unchanged; it writes `clinic.configuration_audit` rows attributed to that account.
  An empty plan writes nothing.
- **Reconciliation keys:** new nullable `provisioning_key` columns on `clinic.doctors` and `clinic.services` (migration
  `ClinicProvisioningKeys`; unique partial indexes, format CHECK), set only by the command. Rows are matched by key, never
  by name. A row with an approved name but no key, active or inactive, is reported with its id and refused; nothing is
  created while it exists. The approved name must belong to exactly one row: another same-name row next to the keyed or
  adopted one, active or not, is refused as ambiguous until it is renamed. The only reuse path is explicit adoption
  (`--adopt-doctor <id>`, `--adopt-service <key>=<id>`), which keeps its id, appointments and history, is audited
  `updated` and never activates: an inactive row needs a deliberate reactivation in the admin UI first. Working hours and links are matched exactly (doctor, weekday, start, end) / (doctor, service).
- **Safety rules:** additive only. The command never deletes, deactivates, shortens, re-times or edits existing values;
  a managed row that differs from the profile (name, duration, buffer, price, inactive) or doctor hours outside the
  approved windows are conflicts to resolve in the admin UI (which checks upcoming appointments, DEC-020). Unrelated
  doctors, services and extra links are left unchanged and reported. Booking data and appointment duration/buffer
  snapshots are never touched; only bookable time and services are added, so no existing appointment can stop fitting.
- **Locks (DEC-020 order):** `clinic.provisioning` advisory lock (serializes concurrent runs; nobody else takes it) →
  managed service rows `FOR UPDATE` (ascending id) → the doctor's exclusive `ClinicScheduleLock` → re-plan → writes +
  audit → commit, with `lock_timeout` 15 s (exit 3, nothing written). Booking's shared schedule lock and the calendar
  exclusion constraint are untouched: in-flight bookings finish first, later ones validate against the new hours.
- **Booking contract:** read-only `IBookingPolicyReader` (Booking.Contracts) lets Clinic validate the policy without
  reading Booking tables.
- **Deferred:** prices and their display, holidays, marketing copy and media, OTP/messaging vendor (public online
  booking stays off in production), doctor login/role, the public website pages, SEO and prelaunch stabilization.

DEC-026 — Appointment Operations: manual No-show with a 15-minute grace and audited immediate staff booking (MVP-014, Issue #30). **Proposed** (implements owner-approved policies).
- **No-show (owner-approved):** staff may record `no_show` for a **confirmed** appointment at or after its booked UTC
  start **+ 15 minutes** (`NoShowPolicy`). The grace is an exact UTC duration on the server clock, judged inside the
  command transaction after the idempotency replay check and the row/version lock. At 14:59 the answer is
  `409 booking.no_show_grace_not_elapsed` with no writes; at exactly 15:00 the change is accepted.
  - It is never automatic: there is no job, no auto-cancel and no change of status from lateness alone.
  - A late patient not marked No-show can still be checked in.
  - The grace is a V1 operational constant, not a setting. The booking-settings form still edits only grid, lead and
    horizon.
- **Transitions:** only `confirmed -> no_show` is added (DEC-019 matrix otherwise unchanged). `completed`,
  `cancelled` and `no_show` are terminal: no undo, cancel or reschedule after a No-show. An earlier attempt is a grace
  error; any non-confirmed source is `409 booking.invalid_state_transition`.
- **Occupancy:** No-show **keeps** the linked calendar entry active, with the same interval including the buffer, even
  when recorded before the scheduled end. There are no penalties in V1.
- **Audit and events:** existing `status_changed` history (actor, optional reason, versions, time), admin idempotency
  record and the existing `booking.appointment_status_changed.v1` outbox event, all in one transaction. Retries are
  exact replays. Payloads carry no reason or patient data, and no new dispatch behaviour is added.
  - `allowedActions` is time-aware, and the detail view exposes `noShowAllowedFromUtc`.
  - The UI asks for an explicit confirmation that the time will not reopen.
  - Patient self-service shows the status read-only (no new action).
- **Immediate staff booking (owner-approved):** an authenticated `clinic_admin` may book **today** inside the minimum
  lead time with `immediateBooking: true` and a mandatory administrative reason (1-500 characters).
  - It bypasses **only** the lead time. The persisted policy is projected with lead = 0, then only starts strictly
    after the server's now (`ImmediateBookingRule`, shared by preview and command).
  - Grid, eligibility, hours, closures, blocks, occupancy, duration + buffer fit, DST and horizon still apply.
  - There is no past, current-instant, off-grid, after-hours, weekend or other-day override.
  - Normal staff bookings and every patient booking keep the lead time unchanged. The public API cannot opt in.
- **Commit path:** unchanged lock order (policy S -> staff key -> doctor schedule S -> fresh validation -> patient
  registration -> calendar entry (exclusion arbiter) -> appointment + staff record + outbox -> commit, bounded deadlock
  retries). The immediate `start > now` rule is checked again with a fresh server clock after every write, right
  before COMMIT. A start reached meanwhile (slow patient registration or lock waits) is `422 booking.slot_not_bookable`
  and the whole transaction rolls back (patient, entry, appointment, staff record, outbox).
- **Evidence:** additive `staff_bookings.booking_mode` (`regular` default for every existing row, `immediate`) and
  `immediate_reason`, tied by a CHECK and append-only (existing trigger).
  - The mode and reason are part of the idempotency fingerprint: changing them under the same key is a conflict.
  - Normal bookings keep the historical v1 fingerprint byte for byte, so existing records keep replaying.
  - Immediate bookings use a versioned v2: a distinct domain prefix `v2:staff_booking:immediate`, then every field as
    `{length}:{value}` plus LF. A `|` in a name or reason can therefore never make two different requests hash alike.
  - The reason is admin-only: in the detail view, never in receipts, events, outbox or logs.
- **Preview:** `GET /api/admin/appointments/immediate-slots?doctorId=&serviceId=` (admin, `no-store`, fail closed).
  The public availability and capabilities endpoints are untouched.
- **Migration:** Booking `AppointmentOperations` (additive). It widens the status CHECKs with `no_show` and adds the two
  columns and their CHECKs. Down refuses once any No-show or immediate booking exists.
- **Out of scope:** reports and dashboards (Phase 3), public content (Phase 4), stabilization including the MVP-013
  same-name rename race (Phase 5), SMS vendor (Phase 6), UAT and go-live (Phase 7). Also out: payments, penalties,
  patient instant booking, after-hours booking and new roles.

DEC-027 — Exact appointment status report and dashboard summary (MVP-015, Issue #32). **Proposed** (implements owner-approved, limited reporting definitions).
- **What is counted (owner-approved):** an exact **current snapshot**. It counts every appointment whose **current**
  scheduled start falls in the chosen clinic-local date range, each **once**, by its **current** status.
  - It is not "created in the range", not lifecycle events, and not a frozen picture of a past day.
  - A later cancellation or status change changes the report on refresh.
  - A reschedule across the boundary moves the same appointment to its current date.
  - History and outbox rows are never counted.
- **Figures:**
  - four primary figures: total (all six statuses), completed, cancelled (staff and patient), no-show (counted once,
    even though its time stays reserved, DEC-026);
  - the remaining statuses, confirmed, checked_in and in_progress, are returned too;
  - `total = confirmed + checkedIn + inProgress + completed + cancelled + noShow`;
  - no money, demographics, outcomes, charts, exports, projections or multi-clinic data.
- **Dates:** `from` and `to` are strict `yyyy-MM-dd`, inclusive, in the persisted clinic time zone (DEC-024,
  `Africa/Cairo`).
  - **UTC bounds:** half-open, from local midnight of `from` to local midnight of `to + 1`. Each boundary is converted
    with that date's own offset (a skipped midnight moves to the first valid minute), so a DST day is 23 or 25 hours,
    never a fixed 24.
  - **Defaults:** `from` = the clinic-local today, `to` = `from`.
  - **Validation:** `from <= to` and at most 366 inclusive days (a technical limit, not a business rule). Dates must lie
    within the representable bounds 0001-01-02..9999-12-30 shared with the admin list.
- **API:** `GET /api/admin/reports/appointments?from=&to=` on the protected `/api/admin` group (`clinic_admin`,
  default-deny, `no-store`). Read-only, with no locks and no writes.
  - **Response:** `{from, to, timeZone, total, confirmed, checkedIn, inProgress, completed, cancelled, noShow}`. No
    references, names, phones or reasons.
  - **Errors:** `400 admin.invalid_report_query` (RFC 9457 with field errors) and
    `503 admin.clinic_timezone_not_configured` (no valid policy). There is never a speculative count.
- **Query:** one statement, `SELECT status, count(*) FROM booking.appointments WHERE start_at_utc >= @from AND
  start_at_utc < @to GROUP BY status`.
  - It uses the existing `start_at_utc` index, one READ COMMITTED snapshot, and no pagination.
  - There are no history, outbox, Clinic or Patients joins, no migration, no materialized view and no job.
  - Separate requests are not claimed to be mutually consistent.
- **UI:**
  - `/admin/reports` (sidebar «التقارير»): two labelled native date inputs filled from the server's answer to the
    first, date-less request (never the browser's zone), the four KPI cards, the remaining statuses, and an
    explanation of the snapshot semantics;
  - the latest selection wins and nothing is stored in the browser;
  - the dashboard keeps its list-based sections and adds an exact "today" summary from the same endpoint, with a
    link to the report;
  - completed, cancelled and no-show appointments are no longer counted or shown as upcoming or "next";
  - the week count stays list-based with its explicit "100+" marker.
- **Deferred:** broader reporting policy (lifecycle-event reports, revenue, doctor/service filters, exports), public
  identity and content (Phase 4), stabilization including the MVP-013 provisioning/rename caveat (Phase 5), SMS
  integration (Phase 6), final UAT and go-live (Phase 7).

DEC-028 — Public website with the approved clinic identity, static prerendering and search metadata (MVP-016, Issue #34). **Proposed** (implements owner-approved facts and DEC-010).
- **Content sources:** identity, doctor, qualification, phones, address, map and normal hours come from
  [CLINIC_PROFILE.md](CLINIC_PROFILE.md) as typed build-time configuration (`BrandConfig`), kept identical by a test.
  No CMS and no new database columns. Services and the doctors offering them come only from `GET /api/services` and
  `GET /api/doctors`: before provisioning, or when the API fails, the page says so and offers the phone; there is no
  built-in service list. Only name, duration and doctors are shown (the public API has no price or buffer).
- **Not published:** marketing claims, specialist or experience statements, prices, reviews, photographs, a copyright
  notice (wording awaits approval) and the provisional mark as an official logo. The emergency number is labelled as a
  contact number, with an explicit statement that it is not a 24-hour service.
- **Routes:** `/`, `/doctor` (the single canonical doctor/about path), `/services`, `/contact`, `/privacy` (draft),
  plus the unchanged `/book` and `/manage-booking`. Header and footer link all of them.
- **Booking honesty:** public pages ask `GET /api/booking/capabilities` in the browser and offer online booking only on
  `onlineBooking: true`; any other answer, an error or no answer shows the booking phone and never a promise. Booking,
  OTP, idempotency and eligibility behaviour are unchanged; their unavailable and error states gained the phone.
- **Rendering (DEC-010):** Angular `outputMode: "static"` (`@angular/ssr` and `@angular/platform-server` are used only
  during the build; no Node server at runtime). Prerendered: `/`, `/doctor`, `/services` (static shell, no catalog),
  `/contact`, `/privacy`. Client-rendered from `index.csr.html`: `/book`, `/manage-booking`, `/admin/**` and unknown
  URLs. API data is requested only in the browser, the hydration HTTP transfer cache is disabled, and
  `npm run check:prerender` verifies the built pages. A change to a fact needs a rebuild.
- **Hosting prerequisite (not chosen here):** the static host must serve each prerendered folder's `index.html`, serve
  `index.csr.html` (**not** `index.html`) for every other path, and serve `/api` from the same origin (DEC-018).
  Unknown URLs then answer HTTP 200 with the application's not-found page. The host should also send
  `X-Robots-Tag: noindex` for `/admin` and `/manage-booking`, because the client-rendered shell gets its robots tag only
  when the application runs.
- **Search metadata:** unique titles and factual descriptions, Open Graph and Twitter summary tags without image or
  URL; `noindex` for the admin portal, booking management and unknown URLs. No canonical URL, sitemap, `robots.txt`
  or structured data until a domain and the content are approved.
- **Privacy:** `/privacy` is a draft limited to implemented behaviour and lists the items awaiting owner and legal
  approval; it must be approved before launch and updated before a messaging provider or host is introduced.
- **Open (owner):** privacy approval, logo, photography, marketing copy and copyright wording; domain and hosting; OTP
  and messaging vendor (online booking stays off in production until then).

DEC-029 — Scope expansion: Electronic Dental Health Record, requirements and architecture foundation (EDHR-001, Issue #37).
- **Owner-approved (Issue #37):** a dentist-authored EDHR is a user-approved scope expansion beyond the MVP, with the
  goals listed in the PRD; this item delivers documents only (no code, migration, spending or deployment); Arabic-first
  modular monolith; `clinic_admin` gains no automatic clinical privilege; synthetic data only.
- **Relation to earlier entries:** DEC-009 ("no medical records in MVP") remains the record of the MVP scope; this entry
  expands scope after it. No earlier entry is changed. The design proposes later changes to behaviour recorded in
  DEC-017, DEC-018, DEC-022 and DEC-023 (public verification no longer renaming a patient; a phone no longer identifying
  one person; multiple staff roles); none takes effect without owner approval in a later item.
- **Proposed (pending architect and owner approval):** everything under [edhr/](edhr/REQUIREMENTS.md), including the
  `ClinicalRecords` module, the identity and migration design, the permission matrix and the backlog.
- **Open:** [edhr/OPEN_DECISIONS.md](edhr/OPEN_DECISIONS.md) (owner, dentist and legal). No compliance claim is made.

DEC-030 — Authorization foundation: fixed staff roles, per-endpoint permissions, doctor-scoped calendar blocks and
access audit (EDHR-002A, Issue #39).
- **Owner-approved (Issue #37 follow-up, Issue #39):** OD-AUTH-01 (fixed code-defined roles `clinic_admin`, `owner`,
  `receptionist`, `doctor`; union of explicit grants; owner not clinical), OD-AUTH-02 (`clinic_admin` is the
  compatibility role; every existing account gets exactly it), OD-AUTH-04 (owner-run offline CLI only), OD-AUTH-07
  (receptionist without reports or calendar blocks; a doctor manages blocks only for the own linked active doctor;
  `clinic_admin` for all; owner none). The matrix is in
  [edhr/ROLES_AND_PERMISSIONS.md](edhr/ROLES_AND_PERMISSIONS.md). OD-AUTH-03, 05, 06, 08 and all identity, clinical,
  legal, storage and go-live decisions remain open.
- **Supersedes** (earlier entries are unchanged): the single-role policy of DEC-018/DEC-020, "only the owner creates
  blocks" style assumptions of DEC-021, and the `clinic_admin` actor check of MVP-013 (now `clinic.configure`).
- **Technical choices:** authorization reads current database roles on every request (no role claim);
  one declared access rule per `/api/admin` endpoint, enforced at startup; staff mutations revalidate access in their own
  transaction under a share lock on the account row (clinic configuration and booking settings included); each request
  reads session and roles from one snapshot; logout and access changes lock the row exclusively; the latter rotate the security stamp and,
  for owner changes, take one advisory lock so the last active owner cannot be removed; append-only
  `identity_access.access_audit`, fail closed (`503 audit.unavailable`); `security_audit_events` becomes append-only too.
- **Rollback:** the migration's Down refuses once any non-backfill role, revocation, link or audit evidence exists.
  After activation, deploying older application code is **unsafe**: it authorizes by the legacy column, which would give
  every account (including doctor, receptionist and owner accounts) full `clinic_admin` access.

DEC-031 — Stable patient identity and booking compatibility (EDHR-002B, Issue #41; PR #40 = 002A merged).
- **Owner technical approval (2026-12-01):** OD-ID-01, 02, 03, 04, 06, 07, 08, OD-PAT-01, the move of formal identity
  verification (OD-PAT-02) to EDHR-002C, and OD-AUTH-09; exact wording in
  [edhr/OPEN_DECISIONS.md](edhr/OPEN_DECISIONS.md).
- **Not approved:** dentist approval of the clinical workflow, legal/privacy approval (in particular of shared-phone
  self-service), phone-sharing activation (OD-ID-05, unavailable in this release), any production migration or
  deployment. No compliance claim.
- **Changes behaviour recorded earlier** (entries unchanged): public verification no longer renames (DEC-017);
  self-service ownership is decided by channel grants and cancellation replay is stricter for another proof (DEC-022);
  a phone no longer identifies one record and staff may choose the record (DEC-023); roles gain four nonclinical
  permissions (DEC-030).
- **Technical choices:** database-enforced record numbers, grant immutability, one active grant per phone before
  activation (per-phone advisory lock in a trigger), one-way markers and append-only evidence; a compatibility trigger
  for inserts of an EDHR-002A rollback build; grant checks share-locked inside booking and cancellation transactions;
  `canonical = self` only; no `verified` status in the database; notifications resolve the current contact and defer
  without consuming attempts; schema `Down` refuses once anything beyond the backfill exists.
- **Rollback:** application rollback only under every check of [edhr/ROLLBACK_RUNBOOK.md](edhr/ROLLBACK_RUNBOOK.md);
  permanently closed by the first name correction (or a future verification) and by activation.

DEC-032 — EDHR-002B review remediation before the EDHR-002C directory (Issue #44, Phase A).
- **Owner technical approval (2026-12-01, synthetic data only):** review the merged EDHR-002B (PR #43) first and fix
  confirmed blockers in a separate Draft PR, independently reviewed and merged by a human before directory work starts.
  The approved EDHR-002C scope is recorded in Issue #44 and is **not** implemented by this change.
- **Technical choices:** "holds a phone" means active grant or contact for the
  one-record-before-activation rule; the contact-only first online booking is flagged, not refused or linked; a phone
  change needs an explicit keep decision before another number's grant survives it without a named granted old number;
  after activation new bookings refuse a quarantined record under a row lock. No schema change.
- **Architect recommendations (2026-12-01, passed on by the owner):** (1) replacing a named old number keeps the
  record's other, independently granted numbers; authorized staff see those surviving grants before confirming and
  nothing unrelated is revoked; (2) the public OTP response stays unchanged beside a contact-only record: a separate
  record and one deduplicated review case, never linked or merged automatically; (3) staff booking under a quarantined
  record stays as it is and grants no new channel authority; the wider booking-status policy (archived, merged,
  quarantined) moves to Issue #44. (1)–(3) needed no code change.
- **Not approved:** dentist, legal or production approval, phone-sharing activation, formal verification, legal
  guardian authority.
- **Status:** merged by the owner in PR #46 (`45c3074`).

DEC-033 — EDHR-002C nonclinical patient directory (Issue #47, implements #44).
- **Owner technical approval (2026-12-01, synthetic data only):** OD-PAT-03 (technical part), OD-AUTH-05 and the
  technical part of OD-LEG-02; exact wording in [edhr/OPEN_DECISIONS.md](edhr/OPEN_DECISIONS.md). Formal identity
  verification (OD-PAT-02) and guardian legal authority (OD-LEG-02) are **split out** into a gated sub-slice
  (roadmap "002C-V"); EDHR-003 stays blocked until it is approved and complete.
- **Changes behaviour recorded earlier** (entries unchanged): `patients.read` now also opens the bounded directory and
  profile; roles gain `patients.write` (clinic_admin, receptionist, doctor), `patients.archive` (clinic_admin, doctor),
  `patients.merge` (doctor) (DEC-030/031); `canonical_patient_id` may now point at another record, but only through a
  merge (DEC-031).
- **Technical choices:** search by `POST` body only; Arabic folding by a database function into a generated
  `search_name` (stored names unchanged) with `pg_trgm`; keyset paging ≤ 50, no total; per-staff in-process rate limit
  (default 30/min, configurable `Patients:Directory`, a technical default, not a policy); registration needs a name and a
  phone or email, uses a per-staff `Idempotency-Key`, the 002B per-phone lock and no-sharing rule, advisory locks on the
  phone's last six digits and the date of birth (the keys a similar-name candidate rule shares, so concurrent
  registrations under different spellings see each other), and re-evaluates up to 20 duplicate candidates in its
  transaction: the acknowledged ids must equal the current candidates exactly (none missing, none extra); registration
  adds a contact, never a grant; ending a contact never revokes a grant on the same number (the 002B revocation does),
  and the profile lists every self-service number that is not an active contact. Demographics, contacts, relationships and status changes append a revision in the same
  transaction (database-enforced). Relationships are labels (`guardian` included) with no access effect. Archive
  changes only the status. Merge: one global advisory lock serializes merges and reversals, rows locked `FOR UPDATE`
  in ascending id order, expected versions, only canonical pointers and the source status change (the database moves a
  pointer only to the target of an unreversed merge listing the record, or back to the source of a reversed one); no appointment,
  subject, proof, receipt, grant, contact or history row moves; append-only merge history; the latest merge into a
  still-canonical target is reversible and lists rows the target gained since.
- **Dates and summaries (architect review of `4308aa4`):** a date of birth is never after the clinic-local date; when the
  clinic zone is unavailable only dates before the UTC date are accepted, and an age is never negative (null instead).
  Booking summaries of a merged cluster cover every record in batches of 50; if any batch fails the whole summary is
  "unavailable", never a partial total.
- **Booking on special records:** archived — books and self-serves as before; merged — no new staff booking, contact,
  grant, relationship or online booking under it (`409 patients.record_merged` with the canonical id for staff; the
  public booking is refused with the existing `verification_required` answer, and resolving the OTP to the merged
  record opens a review case, so staff can grant the phone on the canonical record through the explicit 002B workflow); its existing bookings and grants keep
  working for their own record only (no widening). Quarantined — unchanged from DEC-032.
- **Rollback:** schema `Down` refuses once any directory evidence exists; the application rollback check gains
  `no_directory_write`.
- **Not approved:** dentist, legal, clinical or production approval; real data; phone-sharing activation; verification;
  guardian authority.
- **Status (recorded 2026-12-13):** reviewed head `69bbbca` merged by the owner in PR #48 (`f202ff3`). Evidence:
  backend 788/788 and Angular 244/244 on real PostgreSQL, browser checks 32/32, CI not run (billing). Owner functional
  acceptance 7/7 scenarios: registration with future-DOB refusal; Arabic-normalized search; demographic update with
  revision history; duplicate-candidate acknowledgement; doctor-only merge and reversal; receptionist refused merge,
  including a direct API call with a valid CSRF token (403); archive and reactivation. Issues #44 and #47 closed for
  the approved nonclinical scope. Still pending and **not passed**: formal verification and guardian legal authority
  (002C-V, Issue #49, design proposed in [edhr/VERIFICATION_AND_GUARDIANSHIP.md](edhr/VERIFICATION_AND_GUARDIANSHIP.md),
  not approved), clinical parts (003), and every legal, clinical and production approval.

DEC-034 — EDHR-002C-V: in-person patient confirmation replaces document-based verification (Issue #49; design only).
- **Owner business clarification (2026-12-13):** DentalClinic is a private dental clinic system. Routine intake must not
  require identity documents. The proposed document-based "formal identity verification" is replaced by **in-person
  patient confirmation**: the patient states full name, exact date of birth and sex; a doctor or clinic_admin confirms
  they match the selected record; the system records the event, actor, time, confirmed values and method
  `in_person_patient_confirmation`. This is operational confirmation, not legally certified identity verification. The
  internal status `verified` keeps its name and means exactly this. No national id or passport number, document type,
  photograph or upload is collected. Phone, OTP, booking reference, check-in, relationships, merges and a future QR
  code (backlog Issue #51) never confirm a patient.
- **Owner-approved technical decisions:** OD-VER-T1 independent permission `patients.identity.attest`; T2 append-only
  event table + status projection; T3 one-way activation gate (`patient_confirmation_enabled`, off); T4 demographic
  editing separate from confirmation; T5 no confirmation of archived, merged or quarantined records; T6
  database-enforced evidence integrity. T7 (keyset history paging ≤ 50, no cap) is kept as a required safeguard.
  Rejected technical decisions: none.
- **Owner-approved operational decisions:** OD-VER-01 only `doctor` and `clinic_admin` confirm, correct confirmed
  fields, reject and revoke (not the earlier recommendation that included `receptionist`); `receptionist` and `owner`
  alone never. Consequence, resolved in the design: on a `verified` record the 002B name correction and quarantine also
  need `patients.identity.attest`. OD-VER-02 activation needs its own explicit authorization (none given). OD-VER-06 an
  identity mismatch found at confirmation opens a `verification_mismatch` review case. OD-VER-07 quarantine is not
  lifted in this milestone.
- **Owner business preferences (not dentist or legal approvals):** OD-PAT-02a sex `male`/`female`, `NULL` = not
  recorded, optional at registration, required to confirm, no default, no inference, no `unspecified`, never used for
  access. OD-PAT-02b the routine in-person workflow above, any legally required exception subject to qualified
  approval. OD-VER-03 exact DOB required to confirm; unknown or estimated allowed before; never invented or silently
  converted; future dates refused by the clinic-local date; age never negative.
- **Still pending:** dentist and counsel approval of OD-PAT-02a, OD-PAT-02b and OD-VER-03, which keeps slice V-1 on
  HOLD; OD-VER-04 (counsel check, default no document data), OD-VER-05 (fail-closed merge refusal stays), OD-VER-08
  (whether clinical writes in 003 rely on this confirmation), guardian authority (OD-GRD-*, OD-LEG-02a…e), OD-LEG-01,
  OD-SCOPE-01. EDHR-003 stays blocked (DEC-033). Downstream workflows must not treat `verified` as legal identity
  ([edhr/VERIFICATION_AND_GUARDIANSHIP.md §2.7](edhr/VERIFICATION_AND_GUARDIANSHIP.md#27-downstream-use-what-verified-may-and-may-not-prove)).
- **V-1 backend implemented as a Draft, not approved (2026-12-15):** Draft PR #53 (branch
  `feature/issue-49-v1-in-person-patient-confirmation`) implements V-1 although Issue #49 was still on HOLD; the owner
  asked for the implementation, stating "both given" for the dentist and counsel approvals. No name, qualification,
  date or written record of either approval was provided to Claude. **Unresolved attribution:** the dentist approval
  and the legal/privacy counsel approval of OD-PAT-02a, OD-PAT-02b and OD-VER-03 are therefore recorded only as the
  owner's statement, and those decisions stay "owner preference, professional approval source not documented." The
  gate (`patient_confirmation_enabled`) is off; it can only be inserted in `dc_test_` or `dc_synthetic_` databases. No
  activation is authorized. Issue #49 stays open; V-2, G-1, G-2 and EDHR-003 stay blocked. A merge of PR #53 needs the
  owner, independent review, and the documented professional approvals.
- **Not approved:** any activation, real data, real SMS, production, QR, guardian authority, shared-phone activation.

DEC-035 — V-1 merge reconciliation and V-2 confirmation UI implementation (Issue #49, 2026-12-28).
- **Owner instruction:** after merging #54, the owner instructed merged-version testing, an Issue #49 status update,
  and V-2 confirmation UI implementation with a Draft PR. This authorizes the implementation scope on synthetic data.
- **Starting state:** #53 merged on 2026-12-24; #54 merged on 2026-12-28. Starting `main` is
  `c0334bc0adca8a95c6d34cc84f74a8ef2f661b50`. The 2026-12-15 Draft/HOLD status in DEC-034 is historical.
- **Implementation:** the profile has a confirmation panel and native dialogs for confirmation, confirmed correction,
  revocation and mismatch reporting; registration/demographics have optional sex selectors; merge preview shows each
  record's confirmation status and sex. Controls use `patients.identity.attest`; the server remains the authority.
  An archived confirmed record can be revoked; other archived/merged/quarantined confirmation writes are unavailable.
- **Request handling:** stored values are read-only on confirmation; exact DOB and sex must exist; presence is explicit.
  Each request binds the loaded version and an in-memory idempotency key. Explicit retries of an unchanged uncertain
  request reuse that key. Stale state requires reload and fresh review. No private data enters URLs or browser storage;
  form/history state is cleared on record changes, permission loss and logout.
- **Authorization record:** the owner previously stated dentist and counsel approvals were both given. Their
  professional identities and written records are not supplied here; the implementation does not independently
  certify them. The current owner instruction is retained without requesting the same authorization again.
- **Validation and readiness:** see [edhr/V2_VALIDATION.md](edhr/V2_VALIDATION.md). Draft review remains necessary;
  database integration and browser acceptance are not claimed from unit tests.
- **Separate gates:** confirmation activation remains off; G-1/G-2 guardian authority, EDHR-003, real patient data,
  shared-phone activation, QR, real messaging and production deployment remain outside this slice.
