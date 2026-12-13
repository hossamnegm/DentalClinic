# Roles and permissions

Requirements: [FR-AUTH-01…04](REQUIREMENTS.md#2-authorization-and-audit).

**Status:** the operational part (§2–§6) is **approved and implemented** by EDHR-002A (Issue #39, DEC-030), extended
by the four nonclinical patient permissions of EDHR-002B (Issue #41, DEC-031) and the three nonclinical directory
permissions of EDHR-002C (Issue #47, OD-AUTH-05, DEC-033). Every other permission in §7 remains a **reserved
proposal**: not granted to any role and without any endpoint.

## 1. Before EDHR-002A

One role, `clinic_admin` (database CHECK on `staff_accounts.role`), required by one authorization policy on the whole
`/api/admin` group and by the session validator (DEC-018, DEC-020). The column remains, always `clinic_admin`, and is
**no longer authoritative**.

## 2. Roles

| Role | Intent | Clinical access |
|---|---|---|
| `clinic_admin` (existing) | Compatibility role: the pre-EDHR operational capabilities | **None** |
| `owner` | Configuration, reports, account management, audit | **None inherent** |
| `receptionist` | Appointments | **None** |
| `doctor` | Appointment reading and progress, own calendar blocks | None yet (later slices) |

An account holds zero or more of these fixed, code-defined roles (OD-AUTH-01). Permissions are the **union** of explicit
grants. No inheritance, no wildcard. An account with no active role cannot sign in or use a session.

## 3. Operational permission matrix (authoritative, implemented)

| Permission / action | clinic_admin | owner | receptionist | doctor |
|---|:-:|:-:|:-:|:-:|
| `appointments.read` | ✔ | — | ✔ | ✔ |
| `appointments.manage` (book, reschedule, cancel, check-in, no-show) | ✔ | — | ✔ | — |
| `appointments.progress` (start, complete) | ✔ | — | ✔ | ✔ |
| `calendar.blocks.manage` (create, release) | all doctors | — | — | own linked active doctor only |
| `clinic.configure` (doctors, services, hours, closures) | ✔ | ✔ | — | — |
| `booking.configure` | ✔ | ✔ | — | — |
| `reports.read` | ✔ | ✔ | — | — |
| `accounts.manage` (CLI only; no HTTP endpoint) | — | ✔ | — | — |
| `audit.read` | — | ✔ | — | — |
| `patients.read` (phone lookup, minimum record; 002C: bounded directory search, recent list, nonclinical profile) | ✔ | — | ✔ | ✔ |
| `patients.channel.manage` (grant, revoke, phone change) | ✔ | — | ✔ | ✔ |
| `patients.identity.verify` (002B: name correction, quarantine, review queue only; **no** verification) | ✔ | — | ✔ | ✔ |
| `appointments.subject.assign` | ✔ | — | ✔ | ✔ |
| `patients.write` (002C: registration with duplicate candidates, demographics, contacts, relationship labels, revision history) | ✔ | — | ✔ | ✔ |
| `patients.archive` (002C: archive, reactivate) | ✔ | — | — | ✔ |
| `patients.merge` (002C: merge preview, merge, reversal) | — | — | — | ✔ |
| `patients.identity.attest` (**planned, 002C-V V-1, not implemented**: in-person patient confirmation, confirmed correction, revocation, mismatch rejection; also required for 002B name correction and quarantine of a confirmed record) | ✔ | — | — | ✔ |

`patients.read` is a bounded directory (no list-all, no total, at most 50 per page) and grants no booking. Staff booking still needs `appointments.manage`; choosing a
record also needs `patients.read`, and allowing a phone also needs `patients.channel.manage`. No role changes
automatically. The planned `patients.identity.attest` row records owner decision OD-VER-01 (DEC-034); it is granted to
no role and has no endpoint until slice V-1 is approved and merged ([VERIFICATION_AND_GUARDIANSHIP §2.4](VERIFICATION_AND_GUARDIANSHIP.md#24-authorized-roles-od-ver-01-and-od-ver-t1-approved-by-the-owner)).

Appointment progress is operational. It is **not** clinical encounter finalization. A pure doctor account cannot book,
check in, mark no-show, cancel or reschedule; `doctor` + `receptionist` gains both roles' grants. Authorized staff keep
the existing clinic-wide appointment read; this is not a future multi-doctor clinical access policy (OD-AUTH-03 is open).

## 4. Route map (every `/api/admin` endpoint)

| Access | Endpoints |
|---|---|
| anonymous (HTTPS, same-origin, antiforgery) | `GET auth/csrf`, `POST auth/login` |
| any valid session | `GET auth/me`, `POST auth/logout` |
| `appointments.read` | `GET appointments`, `GET appointments/{reference}`, `GET calendar/blocks`, `POST appointments/patient-summaries` (002C, ids in the body, ≤ 50) |
| `appointments.manage` | `POST appointments`, `GET appointments/immediate-slots`, `POST …/{reference}/cancel`, `POST …/reschedule`, `GET …/reschedule-options` |
| `appointments.progress` | `POST appointments/{reference}/status` (see below) |
| `calendar.blocks.manage` | `POST calendar/blocks`, `POST calendar/blocks/{id}/release` |
| `clinic.configure` | every `doctors…` and `services…` route, reads included |
| `booking.configure` | `GET`/`PUT booking-settings` |
| `reports.read` | `GET reports/appointments` |
| `audit.read` | `GET audit/access` |
| `patients.read` | `POST patients/lookup` (phone in the body), `GET patients/{id}`; 002C: `POST patients/search` (terms in the body), `GET patients/recent`, `GET patients/{id}/profile` |
| `patients.write` (002C) | `POST patients` (registration, `Idempotency-Key`), `GET patients/{id}/revisions`, `PUT patients/{id}/demographics`, `POST patients/{id}/contacts`, `…/contacts/{contactId}/end`, `POST patients/{id}/relationships`, `…/relationships/{relationshipId}/end` |
| `patients.archive` (002C) | `POST patients/{id}/archive`, `POST patients/{id}/reactivate` |
| `patients.merge` (002C) | `POST patients/merge-preview`, `POST patients/merges`, `POST patients/merges/{mergeId}/reversal` |
| `patients.channel.manage` | `POST patients/{id}/phone-change`, `…/phone-revocation`, `POST patients/phone-reassignment` |
| `patients.identity.verify` | `GET patients/{id}/name-revisions`, `POST patients/{id}/name-correction`, `…/quarantine`, `GET patients/review-cases`, `POST patients/review-cases/{id}/resolution` |
| `appointments.subject.assign` | `POST appointments/{reference}/subject` |

Each endpoint carries exactly one declaration (`StaffEndpointAccess`). An endpoint without exactly one stops host
startup, is denied by the authorization handler and fails the route test.

**Status route.** The route needs `appointments.progress`; the handler then requires the exact permission of the target
(`checked_in`, `no_show` → `appointments.manage`; `in_progress`, `completed` → `appointments.progress`) **before any
lookup**, and again inside the transaction, including for replays. `allowedActions` is the intersection of the state and
time rules with the caller's permissions.

## 5. Object-level rule: calendar blocks (OD-AUTH-07)

- `clinic_admin` manages every doctor's blocks (also when the account additionally holds `doctor`).
- `doctor` manages blocks only for the own **actively linked, active** doctor. No link or an inactive doctor: none.
- `owner` and `receptionist` grant nothing here and never widen a doctor's scope.
- Create checks the requested doctor; release checks the **stored** block's doctor. Client-supplied ids never authorize.
- Out of scope and unknown targets are answered identically: `404 booking.doctor_not_found` (create) or
  `404 booking.block_not_found` (release). A missing permission is `403 auth.forbidden` before any lookup.
- Reading blocks needs only `appointments.read`; `canRelease` reflects the caller's scope.

**Race safety.**

- Each request reads its session, account, security stamp, roles and doctor link from **one database snapshot**, so a
  grant committing mid-request cannot give the old cookie new permissions.
- Every privileged write, including idempotent replays (appointments, calendar blocks, clinic configuration, booking
  settings), revalidates that access inside its own transaction and holds the account row `FOR SHARE` until commit.
  `clinic provision --apply` does the same for its actor account.
- Every access change **and logout** locks that row `FOR UPDATE` first, so it either commits before the check (the write
  is refused) or waits for the write. A write already committed is not undone.
- Lock order: account row before any business lock (schedule, booking policy, provisioning, service rows). Booking's
  per-request idempotency locks come before the account row; no holder of the exclusive account lock takes them.
- An own-doctor block change also holds the doctor's schedule advisory lock in shared mode; deactivation takes it
  exclusively.

### Access audit scope (`identity_access.access_audit`)

| Audited | When the row commits |
|---|---|
| Appointment list, detail and reschedule options; calendar block list; audit viewer | before any data is returned |
| Staff booking, status change, cancel, reschedule, block create and release, including idempotent replays | in the mutation's transaction |
| `403 auth.forbidden` and out-of-scope block targets | before the refusal is returned |
| Owner CLI account, role, link and session changes (actor `host_operator`) | in the command's transaction |
| 002C directory search and recent list (one row per disclosed record id, never the term), profile, revision history, merge preview, disclosed duplicate candidates, patient summaries | before any data is returned |
| 002C registration, demographics, contact, relationship, archive, merge and reversal writes | in the mutation's transaction |

If a required row cannot be written, the request answers `503 audit.unavailable` and returns or changes nothing.

The owner reads the audit at `/admin/audit` (or `GET /api/admin/audit/access`).

Both `access_audit` and `security_audit_events` (sign-in and account events) are append-only: a database trigger
refuses `UPDATE` and `DELETE`.

**Production readiness control.** The triggers do not cover `TRUNCATE`. The database role the application runs as must
not own either table or hold `TRUNCATE` or any DDL privilege; privileged maintenance uses a separate role.

Not written to `access_audit`:

- Sign-in, failed sign-in and logout: recorded in `security_audit_events`.
- `401`, antiforgery, origin and rate-limit refusals, and requests that fail validation or business rules.
- Reports (aggregate counts), immediate slots (free times) and clinic or booking settings reads: no patient data.
- Clinic configuration and booking settings writes: recorded in `clinic.configuration_audit` and
  `booking.booking_policy_history`. Their refusals are still audited as `403` above.

## 6. Provisioning, migration and revocation

Owner-run offline CLI only (OD-AUTH-04): see the
[IdentityAccess README](../../src/backend/Modules/IdentityAccess/README.md#owner-cli-the-only-way-to-manage-accounts)
for commands and the rollout runbook.

- Migration `StaffPermissions` gives every existing account `clinic_admin` and nothing else. No account becomes owner or
  clinical by migration; sessions, password hashes and audit history are untouched.
- A real owner who is also the dentist is configured deliberately: `bootstrap-owner`, `grant-role --role doctor`,
  `link-doctor` (and keeps or revokes `clinic_admin` by choice).
- Any role or link change, disable or password reset rotates the security stamp: sessions end on the next request.
- Once an owner exists, the last active `accounts.manage` holder cannot be revoked or disabled.
- `clinic provision --actor` requires an active account holding `clinic.configure`.

## 7. Reserved permissions (proposed, not implemented, not approved)

| Permission | clinic_admin | owner | receptionist | doctor |
|---|:-:|:-:|:-:|:-:|
| `followups.manage` (due date and label only) | ✔ | — | ✔ | ✔ |
| `clinical.read` / `clinical.write` | — | — | — | ✔ |
| `clinical.finalize` / `clinical.amend` | — | — | — | ✔ |
| `clinical.attachments.read` / `.write` | — | — | — | ✔ |
| `clinical.prescribe` / `clinical.print` | — | — | — | ✔ |
| `consent.record` | — | — | — (OD-AUTH-08) | ✔ |
| `consent.templates.manage` | — | ✔ | — | ✔ |
| `import.run` | — | ✔ | — | — |
| `clinical.export` | — | — | — | — (not offered until OD-SEC-04) |

Notes for the owning slices:

- A clinic configuration change refused because of upcoming appointments reports only their number to a caller without
  `appointments.read`; references and start time need that permission.
- The audit viewer returns ids and codes only. It withholds appointment ids from a viewer without
  `appointments.read`, and ids of patient resources from a viewer without `patients.read` (an owner-only viewer sees
  neither). It never holds a record number, name, phone or reason.
- Receptionists never receive diagnoses, images, medical history, alerts, prescriptions, consents' content, plan items
  or follow-up clinical reasons — not as data, counts, badges or error details. Free-text appointment reasons they can
  see must not be used for clinical content.

### Proposed object-level rules for clinical objects

| Rule | Applies to |
|---|---|
| The object belongs to the patient cluster in the route | every clinical object, attachment, link |
| Writes require the account's active doctor link; author = that doctor | all clinical writes |
| Draft edit/discard/finalize: authoring doctor | encounters, plans, prescriptions |
| Amendment: authoring doctor (OD-AUTH-06) | encounters, history revisions of others are new revisions, never edits |
| Appointment doctor = linked doctor for linkage | encounters |
| Download/preview: permission + status `available` + patient scope | attachments, documents |
| Out of scope or unknown id → `404`; missing permission → `403` before lookup | all |

Clinic-wide clinical read for linked doctors is proposed for the one-doctor clinic (OD-AUTH-03) and must be decided
before clinical endpoints ship and again before a second doctor. **Break-glass is not proposed.**

## 8. Frontend behaviour

- `login` and `GET auth/me` add `permissions`, `linkedDoctorId` and `calendarBlockScope` (`all`, `own`, `none`);
  `roles` is kept.
- Routes declare a required permission; a guard shows a "no permission" page and requests no data. Navigation and the
  dashboard hide what the account cannot use.
- `401` signs out locally; `403 auth.forbidden` re-reads the session and leaves a page whose permission is gone.
- The UI is a convenience; the server decides.
