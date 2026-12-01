# EDHR architecture (proposed)

**Status:** proposed design for DEC-029. It extends [../ARCHITECTURE.md](../ARCHITECTURE.md) and changes none of its
approved rules: one ASP.NET Core modular monolith, vertical slices, PostgreSQL, a schema per module, contracts-only
cross-module references (DEC-005, DEC-015). No microservices, message broker, generic repository or mediator library.

## 1. Current baseline that shapes the design

Verified in source at base commit `4bed608`:

| Fact | Where | Consequence |
|---|---|---|
| One patient row per phone (unique `phone_e164`) | `PatientsDbContext` | Families cannot have separate records today |
| Public OTP verification **overwrites the name** of the row that holds the phone, including staff-entered rows | `OtpService.UpsertPatientAsync` | Must stop before any record becomes clinical |
| Staff booking reuses the row by phone and never renames | `StaffPatientRegistry` | Needs explicit selection once phones can be shared |
| `appointments.patient_id` is immutable | trigger `tr_appointments_provenance_immutable` | Merge and correction must not rewrite appointments |
| One role column, CHECK `clinic_admin`; the session validator and the policy require it | `IdentityAccess` | Multi-role needs a deliberate authorization refactor |
| The whole `/api/admin` group requires `clinic_admin`; HTTPS, CSRF and `no-store` middleware keys on that path prefix | `Program.cs`, `UseAdminRequestProtection` | New staff routes stay under `/api/admin` |
| No link between a staff account and a doctor | schema | New link needed for authorship |
| `security_audit_events` has no database append-only trigger | IdentityAccess migrations | Add one with the new access audit |
| Management proofs store the patient that owned the phone at verification | `ManagementProof` | Ownership rule must stay compatible |

## 2. Module ownership

| Module | Owns (schema) | Adds for EDHR |
|---|---|---|
| Patients (`patients`) | Identity, demographics, contacts, relationships, channel grants, merge, reconciliation, OTP and proofs | Directory, registration, merge, identity contracts |
| Booking (`booking`) | Availability, appointments, calendar, outbox | Append-only appointment subject; read/lock contract; patient appointment summaries |
| Clinic (`clinic`) | Doctors, services, schedules | Nothing structural |
| IdentityAccess (`identity_access`) | Accounts, sessions, security audit | Role assignments, doctor links, permissions, access audit; first contracts project |
| Notifications | Transports | Follow-up reminder contract, only when approved |
| **ClinicalRecords (`clinical`)** — new | Medical history, encounters, odontogram, periodontal, attachments, plans, prescriptions, consents, follow-ups, timeline, import | New module and contracts project |

### One module or several?

| Option | For | Against |
|---|---|---|
| **A. One `ClinicalRecords` module with vertical slices (recommended)** | Database composite keys can enforce same-patient consistency across encounters, files, plans and consents; one permission boundary; no new cross-module protocols | Large module; needs discipline between slices |
| B. Separate Clinical and Documents modules | Isolates file handling | Same-patient checks become cross-schema contracts without foreign keys; more transactions across modules |
| C. Clinical data inside Patients | Fewer projects | Mixes demographics (reception) with diagnoses (doctor); weakens least privilege |

Recommendation: **A**. File handling is isolated behind an internal storage abstraction, so it can be extracted later.

## 3. Dependency direction

```mermaid
flowchart LR
  CR[ClinicalRecords]
  BK[Booking]
  PT[Patients]
  CL[Clinic]
  IA[IdentityAccess]
  NT[Notifications]
  CR -->|Patients.Contracts| PT
  CR -->|Booking.Contracts| BK
  CR -->|Clinic.Contracts| CL
  CR -->|IdentityAccess.Contracts| IA
  CR -.->|Notifications.Contracts, reminders only| NT
  BK -->|Patients.Contracts| PT
  BK -->|Clinic.Contracts| CL
  BK -->|Notifications.Contracts| NT
  BK -->|IdentityAccess.Contracts| IA
  PT -->|IdentityAccess.Contracts| IA
  PT -->|Notifications.Contracts| NT
  NT -->|Patients.Contracts| PT
  CL -->|IdentityAccess.Contracts| IA
  CL -->|Booking.Contracts| BK
  IA -->|Clinic.Contracts| CL
```

Arrows mean "references the contracts project of", never an implementation. Today's references already include
`Clinic ⇄ Booking` contracts, `Booking → Patients, Notifications`, `Patients → Notifications` and
`Notifications → Patients`; the `IdentityAccess` and `ClinicalRecords` arrows are new. Rules:

- Booking, Patients, Clinic and IdentityAccess **never** depend on ClinicalRecords. Booking correctness never depends
  on clinical data; the state machine gives the needed guarantee (§5).
- Contracts projects keep the existing rules: interfaces, records, enums and stateless static classes, no references.
- Runtime DI must stay acyclic: a contract implementation must not require, in its constructor, a contract whose
  implementation requires it back.
- Screens that need data of two modules (directory rows plus next appointment) call both APIs from the browser; this
  avoids new back-references such as Patients → Booking.
- `ModuleBoundaryTests` must be extended: sixth module, the new contracts assemblies and their counts.

## 4. Contracts (indicative signatures, to be refined in feature PRs)

**Implemented by EDHR-002A (DEC-030), replacing the first two rows' indicative names:** `StaffAccessSnapshot` +
`StaffRoles`/`StaffPermissions`/`StaffEndpointAccess`, `IStaffAccessGuard.RevalidateAsync(account, session, tx)`,
`IAccessAudit.RecordAsync(entry, tx)` / `RecordCommittedAsync(entry)` (IdentityAccess.Contracts), and
`IClinicDoctorStatusReader` (Clinic → IdentityAccess, Booking). Lock order for staff mutations: policy lock (where
used) → idempotency key → **staff account row `FOR SHARE`** → doctor schedule lock → booking rows. Access changes take
the owner advisory lock, then the account row `FOR UPDATE`, and never a booking or schedule lock.

| Contract | Owner → consumer | Purpose |
|---|---|---|
| `ICurrentStaff`, `Permissions` constants | IdentityAccess → all | Staff id, session id, permissions, linked doctor |
| `IAccessAudit.RecordAsync(entry, DbTransaction?)` | IdentityAccess → all | Audit in the caller's transaction, or committed before a read returns |
| `IPatientIdentityReader.GetClusterAsync(id)` | Patients → ClinicalRecords, Booking | Canonical id, member ids, statuses |
| `IPatientIdentityGate.LockForClinicalWriteAsync(id, tx)` | Patients → ClinicalRecords | `FOR SHARE` on the record; checks verified/quarantine/merged |
| `IPatientContactReader` (existing, versioned) | Patients → Booking, Notifications | Phone becomes nullable (guardian-less or no-phone record) |
| `IPatientVerification`, `IPatientManagementVerification` (existing, extended) | Patients → Booking | Ownership by channel grant, checked in the caller's transaction |
| `IStaffPatientRegistry` (existing, extended) | Patients → Booking | Optional selected patient id; selection-required outcome |
| `IAppointmentClinicalReader.LockForLinkAsync(appointmentId, tx)` | Booking → ClinicalRecords | Booking record id, subject id, doctor id, status, version, start; `FOR SHARE` |
| `IPatientAppointmentHistoryReader` | Booking → ClinicalRecords | Cursor-paged appointment events for the timeline |
| `IClinicDirectory` (existing) | Clinic → ClinicalRecords, IdentityAccess | Doctor labels and existence |

Passing a `DbTransaction` follows the existing `IStaffPatientRegistry` precedent (same database and data source). The
callee touches only its own schema. There are no cross-schema foreign keys or joins.

## 5. Transaction boundaries and cross-module consistency

Every command is one local PostgreSQL transaction (READ COMMITTED with explicit locks), with bounded whole-attempt
retry on deadlock (40P01) as today. No distributed transaction or saga.

**Global lock order** (a command takes only what it needs, always in this order):

1. `booking:policy` advisory (existing, shared)
2. idempotency-key advisory lock
3. doctor schedule advisory lock (existing)
4. OTP challenge row (verification only)
5. per-phone advisory lock `patients.channel:{phone}`
6. patient rows, ascending id
7. appointment row, then calendar entry row (existing order)
8. channel grant row
9. ClinicalRecords aggregate rows (parent before child)

| Race | Outcome |
|---|---|
| Encounter finalize vs appointment cancel | Finalize needs `in_progress`/`completed`; from these, cancel and no-show are impossible (DEC-019/026). With `checked_in`, the share lock serializes: cancel first → finalize refused; draft stays, can be unlinked |
| Encounter link vs subject reassignment | Subject change needs `FOR UPDATE` on the appointment and is allowed only before `in_progress`; finalize therefore sees a stable subject |
| Clinical write vs patient merge | Write holds `FOR SHARE`; merge holds `FOR UPDATE`. Loser sees `patients.record_merged` |
| Cancellation vs grant revocation | Grant share-locked inside cancellation; whichever commits first wins deterministically |
| Two finalizations / double click | Version + idempotency; one wins |
| Two live encounters for one appointment | Partial unique index |

A Booking change **after** clinical linkage cannot invalidate it: the only mutations possible from `in_progress` or
`completed` are completion. Rescheduling applies only to `confirmed`. Any future new Booking transition must re-check
this argument (a Booking test must pin it).

**Events:** modules integrate synchronously through contracts. An outbox is needed only for reminders (FR-FU-02); it
would live in `clinical` with the Booking outbox pattern.

## 6. API, versioning, idempotency and errors

- Routes: `/api/admin/patients/...` (Patients), `/api/admin/clinical/patients/{patientId}/...` and
  `/api/admin/clinical/{resource}/{id}` (ClinicalRecords), `/api/admin/account/...` unchanged.
- The host group `/api/admin` changes from "requires `clinic_admin`" to "requires an authenticated staff session", and
  **every** endpoint must declare one permission. A startup assertion and a route-enumeration test fail on any route
  without it. This refactor ships first and alone (EDHR-002A).
- Ids are opaque UUIDs; record numbers, names, phones and search terms never appear in URLs.
- Contracts and events are additive; breaking a contract requires a new version suffix (events already use `.v1`).
- Idempotency, `expectedVersion`, error codes and status mapping: [REQUIREMENTS §1](REQUIREMENTS.md#1-conventions-that-apply-to-every-requirement).
- Lists use keyset cursors that are opaque, integrity-protected and bound to the patient and filter; authorization is
  re-evaluated on every page.

## 7. Attachment storage

Internal abstraction `IClinicalObjectStore` (not a cross-module contract):

```
PutNewAsync(opaqueKey, encryptedStream)   // fails if the key exists
OpenReadAsync(opaqueKey)
ExistsAsync / ListAsync(prefix)           // reconciliation only
DeleteAsync(opaqueKey)                    // retention/cleanup job only
```

```mermaid
stateDiagram-v2
  [*] --> pending_upload: metadata row committed
  pending_upload --> quarantined: bytes written, size and SHA-256 recorded
  pending_upload --> abandoned: timeout or client failure
  quarantined --> rejected: bad content or malware
  quarantined --> quarantined: scanner unavailable (retry, stays unreadable)
  quarantined --> available: clean scan
  available --> entered_in_error: reasoned removal, bytes kept
  abandoned --> purged: cleanup job
  rejected --> purged: after approved retention
  entered_in_error --> purged: only under approved retention policy
  available --> purged: only under approved retention policy
```

- Object write and database commit are not atomic. Order: commit `pending_upload` → write object → commit
  `quarantined`. A reconciliation job reports orphans (object without row) and missing objects (row without object).
- Keys are random (≥ 128 bits), carry no patient information, and are never returned to clients.
- Envelope encryption: a data key per object, wrapped by a key-encryption key held outside database and object store;
  key id on the row; rotation re-wraps data keys. Missing key configuration fails closed.
- Providers: a local-disk adapter for development and tests only. Production provider, scanner and key custody are
  owner decisions (OD-ST-01, OD-ST-04); until then `503 attachments.not_configured`.

## 8. Timeline and projections

The timeline is computed on read: each source (ClinicalRecords tables, Booking contract) returns at most `limit` items
after the cursor, already permission-filtered; the handler merges and cuts to `limit`. No materialized cross-module
table in V1 (nothing to rebuild or leak). Odontogram current state is likewise a query over finalized versions;
materialize only if measured performance requires it.

## 9. Configuration and fail-closed switches

| Capability | Default | Enabled by |
|---|---|---|
| Clinical module in production | Off | Go-live gate (ROADMAP §4) |
| Attachments | Off | Storage, key, scanner and size limits configured |
| Periodontal | Off | Dentist-approved convention recorded |
| Prescriptions | Off | Legal/professional approval recorded |
| Consent recording | Off for a template kind | An approved template exists |
| Reminders | Off | Provider, content and consent policy |
| Shared-phone records | Off | Owner-run activation (IDENTITY §7) |

No business-policy value gets a code default (DEC-016 pattern).

## 10. Migrations and operations

Module migrations stay independent, reviewed, never applied at startup, additive first, with `Down` refused once data
that would be lost exists. Order across modules for EDHR: IdentityAccess → Patients → Booking → ClinicalRecords.
Recommended: separate database roles for migrations (owner) and the application (no `ALTER`, no trigger disabling).
See [DATABASE_DESIGN](DATABASE_DESIGN.md) and [IDENTITY_AND_MIGRATION](IDENTITY_AND_MIGRATION.md).
