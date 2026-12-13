# EDHR requirements (EDHR-001, Issue #37)

**Status:** the *scope expansion* (a dentist-authored Electronic Dental Health Record) is owner-approved as a goal
(Issue #37). Every rule below is a **proposed design** until the owner and the independent reviewer approve it.
Clinical and legal rules marked `[CL]` or `[LEGAL]` also need a dentist or qualified legal review. Nothing here is
implemented.

Companion documents: [ARCHITECTURE](ARCHITECTURE.md), [DATABASE_DESIGN](DATABASE_DESIGN.md),
[IDENTITY_AND_MIGRATION](IDENTITY_AND_MIGRATION.md), [ROLES_AND_PERMISSIONS](ROLES_AND_PERMISSIONS.md),
[SECURITY_AND_PRIVACY](SECURITY_AND_PRIVACY.md), [CLINICAL_WORKFLOWS](CLINICAL_WORKFLOWS.md),
[UX_DESIGN](UX_DESIGN.md), [IMPLEMENTATION_ROADMAP](IMPLEMENTATION_ROADMAP.md),
[ACCEPTANCE_CRITERIA](ACCEPTANCE_CRITERIA.md), [OPEN_DECISIONS](OPEN_DECISIONS.md).

## 0. Scope

**Owner-approved goals (Issue #37):** patient directory and profile; stable identity with family/shared-phone support
and safe migration; versioned medical history and alerts; encounters; odontogram and periodontal chart; imaging and
documents; treatment plans; prescriptions; authorized timeline; consents; follow-ups and a legacy-record import
design. Arabic-first, within the existing modular monolith.

**Not in scope:** billing and accounting, a public clinical portal, automated diagnosis, drug selection, dose
suggestions or interaction checking, a diagnostic DICOM viewer (deferred), electronic signatures (deferred), real
patient data import, any paid vendor or provisioning, multi-clinic tenancy.

## 1. Conventions that apply to every requirement

### 1.1 Field classification

| Mark | Meaning |
|---|---|
| **M** | Mandatory: the server refuses the command without it |
| **O** | Optional |
| **D** | Derived by the server; never accepted from a client |
| **S** | Sensitive: clinical or high-risk personal data. Never in logs, URLs, outbox payloads, error messages or browser storage |

All patient data is personal data. **S** marks data that additionally needs clinical permission or extra handling.

### 1.2 API, errors and authorization

- All EDHR routes are under the protected `/api/admin` prefix, so the existing HTTPS, same-origin, antiforgery and
  `Cache-Control: no-store` protections apply (DEC-018). There is no anonymous EDHR route.
- Errors are RFC 9457 problems with a stable `code` (DEC-013). Validation errors name fields and never echo values.
- `401 auth.unauthenticated`; `403 auth.forbidden` when the account lacks the permission (decided before any data is
  read); `404 <area>.not_found` both for unknown ids and for objects outside the caller's scope;
  `409` state conflicts; `412 <area>.version_mismatch`; `422` business-rule refusals; `429 rate_limit.exceeded`;
  `503 <area>.not_configured` or `.temporarily_unavailable` for fail-closed conditions.
- Every endpoint declares exactly one permission ([matrix](ROLES_AND_PERMISSIONS.md)). Object-level checks (patient
  cluster, doctor ownership, parent-child consistency) run on the server for every id in the request.

### 1.3 Concurrency, idempotency and history

- Every mutable aggregate has an integer `version`. Changes require `expectedVersion`; a stale value gets 412 and
  nothing is written.
- Creates and state transitions require `Idempotency-Key`, unique per (staff, key) with a request fingerprint. Exact
  replay returns the same resource (`Idempotent-Replayed: true`); a changed payload returns
  `409 <area>.idempotency_key_conflict`. The idempotency store holds ids and hashes only, never clinical text.
- One PostgreSQL transaction per command; all rules are revalidated inside it under row locks.
- Clinical content is never deleted or overwritten once finalized or issued. Mistakes are corrected by a new attributed
  revision with a mandatory reason, or marked `entered_in_error`; the original stays readable to authorized doctors.
- Times are stored in UTC and shown in the clinic time zone (`Africa/Cairo`, DEC-024); calendar dates (DOB, clinical
  dates) are stored as dates. Numbers, phones, tooth codes and references use Latin digits (DEC-012).

### 1.4 Reading a requirement

Each requirement states what is specific to it. Where it has no **Fields** line, it introduces no new input beyond the
table or requirement it names. Where it has no **Validation**, **Errors** or **Concurrency** line, exactly §1.2 and
§1.3 apply. "S", "M", "O" and "D" are the marks of §1.1.

### 1.5 Text limits (proposed technical bounds, not clinical policy)

Names 2–100 characters (existing rule); short labels ≤ 200; reasons 1–500; clinical free text ≤ 4,000 per field.
Control characters are refused (line breaks allowed in multi-line clinical fields).

---

## 2. Authorization and audit

### FR-AUTH-01 Roles and permissions
- **Fields:** role assignment: account (M), role `clinic_admin` | `owner` | `doctor` | `receptionist` (M), granted
  by/at (D), revoked by/at (D).
- **Workflow:** permissions are a fixed code-defined map from roles; an account holds zero or more active roles and its
  permissions are their union. Default-deny: an account without an active role can sign in to nothing.
- **Validation:** unknown role refused; one active assignment per (account, role).
- **Errors:** `403 auth.forbidden`.
- **Authorization:** enforced per endpoint on the server; the UI only hides what the server would refuse.
- **Concurrency:** a role change rotates the account's security stamp in the same transaction, so existing sessions
  end on their next request.
- **Rule (approved, OD-AUTH-02, DEC-030):** existing `clinic_admin` accounts keep exactly their current operational
  capabilities and gain **no** clinical permission. Patient demographic permissions are reserved for later slices.
- **Acceptance:** AC-AUTH-01.

### FR-AUTH-02 Doctor–staff association and clinical scope
- **Fields:** staff account (M), doctor id (M), active from/to (D), actor (D).
- **Workflow:** a clinical write needs the `doctor` role **and** one active link to an active doctor. The server derives
  `doctorId` from the link; clients never choose the author. (Clinical writes arrive with later slices.)
- **Operational scope (approved, OD-AUTH-07, implemented in 002A):** a doctor creates and releases manual calendar
  blocks only for the own actively linked active doctor; `clinic_admin` for all doctors; `owner` and `receptionist` for
  none. Out of scope is answered as not found.
- **Validation:** at most one active link per account and per doctor; the doctor must exist (Clinic contract).
- **Errors:** `403 clinical.doctor_link_required`, `409 auth.doctor_link_conflict`.
- **Authorization:** links are managed only through FR-AUTH-03.
- **Scope (proposal, OD-AUTH-03):** every linked doctor may read all clinical records of the single clinic; may create,
  edit and finalize only their own drafts; may amend only records they authored.
- **Concurrency:** link changes rotate the security stamp.
- **Acceptance:** AC-AUTH-02.

### FR-AUTH-03 Provisioning, migration and revocation
- **Workflow:** owner-run offline CLI only (as DEC-018): grant/revoke role, link/unlink doctor, with preview and
  explicit confirmation. No registration endpoint, seed or default credential. An in-app account screen is deferred
  (OD-AUTH-04).
- **Validation:** refuse removing the last active account with `accounts.manage`, once any account holds it.
- **Errors:** CLI refusal with a non-zero exit code and no partial change.
- **Authorization:** whoever can run commands on the host with database access (owner).
- **Migration:** each existing account gets exactly one `clinic_admin` assignment; nothing else.
- **Concurrency:** idempotent commands under an account row lock.
- **Acceptance:** AC-AUTH-03.

### FR-AUTH-04 Access audit
- **Fields:** actor staff id, session id, permission, action (`read`, `search`, `list`, `create`, `update`, `finalize`,
  `amend`, `print`, `download`, `export`, `denied`), resource type and id, patient id, outcome, UTC time (all D).
  No names, search terms or clinical content.
- **Workflow:** writes audit in the same transaction as the change; reads of clinical data, searches, prints, downloads
  and exports commit the audit row **before** data is returned.
- **Errors:** if the audit cannot be written: `503 audit.unavailable` and no data (fail closed).
- **Authorization:** only `audit.read` may query; querying is itself audited. Append-only in the database.
- **002A scope (implemented):** appointment list, detail and reschedule options, calendar block list and the audit
  query (committed before data is returned); appointment booking, status, cancel, reschedule, block create/release and
  their replays (same transaction); CLI account and access changes (actor `host_operator`); `403` denials and out-of-scope
  block attempts. Not in this table: login/logout (security audit), `me`, CSRF, immediate slots, reports (aggregates),
  and clinic configuration and booking settings (their reads are unaudited; writes keep their own audit tables). No
  patient id yet.
- **Acceptance:** AC-AUTH-04.

---

## 3. Patient directory and profile

### Profile fields

| Field | Class | Rule |
|---|---|---|
| Patient id | D | Existing `patients.patients.id` (UUID), immutable for life |
| Record number | D | Unique, human-readable, never reused (format OD-PAT-01) |
| Full name | M | 2–100 characters (existing rule) |
| Date of birth | M (precision `exact`) to confirm the patient in person; O at registration | Not after the clinic-local date; precision `exact` or `estimated`; never invented |
| Age | D | From DOB at the clinic-local date; flagged "approximate" when estimated; never stored |
| Sex | M to confirm the patient in person; O at registration | `male` or `female`; `NULL` = not recorded; no default, never inferred (owner preference OD-PAT-02a, dentist and legal approval pending) |
| Primary contact | M | An own phone, or a guardian/related contact |
| Alternative contacts | O | Phones with relationship label |
| Address | O, S | Free text lines and area |
| Email | O | Syntax check only; never used to send without an approved channel |
| Occupation | O, S | Short text |
| Guardian / dependent relationships | O (M for minors if the owner sets the rule, OD-LEG-02), S | FR-PAT-04 |
| Emergency contact | O, S | Name, phone, relationship; grants no access |
| Created date | D | Existing `created_at_utc` |
| Last visit | D | Latest `completed` appointment; doctors also see the latest finalized encounter date |
| Next appointment | D | Earliest future `confirmed` appointment |
| Record status | D | `active`, `archived`, `merged` |
| Identity status | D | `unverified`, `provisional`, `verified`, `quarantined` |

**Status (Issue #47, DEC-033):** FR-PAT-02…10 are implemented within the owner-approved **nonclinical** scope.
Differences from the text below, as built:

- Fields: no sex, occupation or national id; a contact is a phone (contact point) or an email; DOB optional with
  precision `exact`/`estimated`; unknown age is shown as unknown.
- FR-PAT-03/10: no record can be verified (database), so the verified-record rules and verified reasons are deferred
  to the gated verification sub-slice (002C-V). The name is changed only by the 002B name correction.
- FR-PAT-04: relationship kinds `parent`, `guardian`, `spouse`, `child`, `sibling`, `emergency`, `other` (see
  `RelationshipKinds`; a dependent is recorded as `child` or with `other`), to a record **or** a name + phone; one active primary per kind; **no**
  legal-authority flag or validity dates (OD-LEG-02). Contacts are phones without `belongs to`/notification fields.
- FR-PAT-06: no clinical last-encounter date (003). Summaries use `POST appointments/patient-summaries`
  (`appointments.read`); a failure shows "unavailable".
- FR-PAT-09: no clinical rows exist yet; merge, preview and reversal are as specified for nonclinical rows. A name or
  phone search that matches a merged record answers with its canonical record.
- FR-PAT-02/04: clearing the email is refused (`patients.last_contact`) when no phone contact is active. Without a
  related record, a duplicate relationship means the same kind, name and phone (a family may share one phone).
- Booking: archived records book as before; nothing new is filed under a merged record (DEC-033).
- A stale `expectedVersion` answers `409 patients.version_mismatch` (the existing 002B code), not `412`.
- Stable error codes added: `patients.invalid_search`, `patients.search_rate_limited` (429),
  `patients.duplicate_candidates` (with `candidates`), `patients.record_merged` (with `canonicalPatientId`),
  `patients.merge_not_allowed`, `patients.merge_not_reversible`, `patients.relationship_conflict`.

### FR-PAT-01 Record identity
- **Workflow:** every patient row has an immutable id and a unique record number from a database sequence. Existing
  rows are numbered by the migration; ids, appointments and proofs are unchanged.
- **Validation:** id and record number are immutable (database trigger); numbers are never reused; gaps are allowed.
- **Errors:** none user-facing. **Authorization:** `patients.read`. **Concurrency:** the sequence and unique index.
- **Acceptance:** AC-PAT-01.

### FR-PAT-02 Standalone registration
- **Fields:** profile table above. **Workflow:** staff register a patient without a booking: enter data → server
  returns duplicate candidates (FR-PAT-08) → staff pick an existing record or acknowledge and create.
- **Validation:** name, at least one contact; E.164 phones; DOB rules.
- **Errors:** `400 patients.invalid_request`, `409 patients.duplicate_candidates` (with candidate ids),
  `409 patients.phone_sharing_not_enabled` (before activation, see IDENTITY doc).
- **Authorization:** `patients.write`. **Concurrency:** idempotency key; per-phone advisory lock so concurrent
  registrations see each other.
- **Acceptance:** AC-PAT-02.

### FR-PAT-03 Profile view and edit
- **Workflow:** view shows demographics; clinical tabs appear only with clinical permission. Edit sends the full
  demographic section with `expectedVersion`.
- **Validation:** per table. A verified record cannot lose DOB or sex.
- **Errors:** `404 patients.not_found`, `412 patients.version_mismatch`, `409 patients.record_merged`
  (includes the canonical id).
- **Authorization:** `patients.read` / `patients.write`. **Concurrency:** version. **Acceptance:** AC-PAT-03.

### FR-PAT-04 Contacts, guardians, dependents and emergency contacts
- **Fields:** contact: kind (M), value (M), label primary/alternative (M), belongs to `self` | `guardian` | `other`
  (M), booking notifications flag (O). Relationship: dependent (M), related patient id **or** name + phone (M), type
  (M), legal-authority flag with how it was checked (O, S), valid from/to (O).
- **Workflow:** add, end (never delete), replace. A relationship does not by itself allow a phone to manage bookings
  (that is a channel grant, FR-IDN-02) and never grants clinical access.
- **Validation:** no self-relationship; one active primary contact per patient; no duplicate active relationship.
- **Errors:** `400 patients.invalid_request`, `409 patients.relationship_conflict`, `412`.
- **Authorization:** `patients.write`. **Concurrency:** patient version. **Acceptance:** AC-PAT-04.

### FR-PAT-05 Directory and bounded search
- **Workflow:** `POST /api/admin/patients/search` (body, so terms never appear in URLs) by name, phone or record
  number; status filter (default active); keyset paging.
- **Validation:** name ≥ 2 characters after normalization (proposal), phone ≥ 6 digits or full E.164, record number
  exact; `limit` ≤ 50; no total count; no empty "list all" query beyond the recent-patients page.
- Arabic matching normalizes hamza forms of alef, alef maqsura/ya, ta marbuta/ha, tatweel and diacritics for search
  only; stored names are unchanged.
- **Errors:** `400 patients.invalid_search`, `429`.
- **Authorization:** `patients.read`; audited as `search` without the term; per-staff rate limit.
- **Concurrency:** read-only. **Acceptance:** AC-PAT-05.

### FR-PAT-06 Derived age, last visit and next appointment
- **Workflow:** age is computed on read. Visit/appointment summaries come from a batched Booking endpoint for the ids
  on the page (at most 50), and the clinical last-encounter date from ClinicalRecords for doctors only.
- **Errors:** if a summary cannot load, the profile still shows with "unavailable", never a blank meaning "none".
- **Authorization:** `appointments.read`; `clinical.read` for encounter dates. **Concurrency:** current snapshot.
- **Acceptance:** AC-PAT-06.

### FR-PAT-07 Archive and reactivate
- **Fields:** reason (M). **Workflow:** archive hides the record from default search. It deletes nothing, cancels no
  appointment and revokes no grant. The UI warns when a future appointment exists.
- **Errors:** `409 patients.record_merged`, `412`. **Authorization:** `patients.archive`.
- **Concurrency:** version. **Acceptance:** AC-PAT-07.

### FR-PAT-08 Duplicate detection
- **Workflow:** candidates by (a) same phone, (b) similar normalized name with same DOB, (c) similar name and phone
  suffix. Shown with minimal fields; staff decide. **No automatic merge or link.**
- **Validation:** at most 20 candidates. **Errors:** `409 patients.duplicate_candidates` until the exact candidate ids
  are acknowledged; a new candidate appearing meanwhile returns it again.
- **Authorization:** `patients.write`. **Concurrency:** evaluated inside the create transaction.
- **Acceptance:** AC-PAT-08.

### FR-PAT-09 Controlled merge and reversal
- **Fields:** source id, target id, reason (all M), both expected versions (M), comparison confirmation (M).
- **Workflow:** preview (side by side: demographics, contacts, appointment and record counts for doctors) → confirm →
  the source becomes `merged`; the canonical id of the source and of every record previously merged into it points at
  the target. **No appointment or clinical row is moved, re-pointed or deleted**; reads of the target include the
  cluster's records, labelled with their origin. New records and demographic edits on a merged record are refused;
  amendments of its existing records remain possible and keep their origin id. Channel grants are not copied or
  widened. The latest merge can be reversed with a reason; records created on the target after the merge stay on the
  target and are listed for review.
- **Validation:** source ≠ target; both active (not merged); archived records allowed with warning.
- **Errors:** `409 patients.merge_not_allowed`, `409 patients.record_merged`, `412`.
- **Authorization:** `patients.merge` (doctor, proposal OD-AUTH-05). **Concurrency:** both rows locked `FOR UPDATE`
  in ascending id order; clinical writes hold `FOR SHARE`. **Acceptance:** AC-PAT-09.

### FR-PAT-10 Correction history
- **Fields:** changed values, actor, time (D), reason (M for name, DOB and sex on a verified record).
- **Workflow:** every demographic change appends a revision snapshot in the same transaction.
- **Authorization:** history readable with `patients.write`. **Concurrency:** version. Append-only in the database.
- **Acceptance:** AC-PAT-10.

---

## 4. Identity and booking ownership

Full design: [IDENTITY_AND_MIGRATION](IDENTITY_AND_MIGRATION.md).

**Status (Issue #41, DEC-031):** PAT-01 and IDN-01…08 are owner-approved for implementation in EDHR-002B, except the
confirmation part of IDN-05 (now in-person patient confirmation, 002C-V, DEC-034) and the clinical-write enforcement (EDHR-003). Dentist, legal and
production gates are not approved. Where this section and [IDENTITY §0](IDENTITY_AND_MIGRATION.md#0-implemented-in-edhr-002b)
differ, §0 describes what was built.

### FR-IDN-01 Identity independent of the communication channel
- A patient id identifies a person's record. Phones are contact points and booking channels that can be shared,
  changed or reassigned without changing ids. **Errors:** none. **Authorization:** n/a. **Concurrency:** per-phone
  advisory lock replaces reliance on the unique phone column. **Acceptance:** AC-IDN-01.

### FR-IDN-02 Channel grants: verified channel is not patient authorization
- **Fields:** phone (M, S), patient id (M), source (D), status (D), granted/revoked at and by (D), reason (M to revoke
  or grant by staff).
- **Workflow:** OTP proves control of a phone at one moment. An active grant says that phone may self-manage bookings
  created under that record. Neither gives clinical access.
- **Validation:** one active grant per (phone, patient). **Errors:** `409 patients.grant_conflict`.
- **Authorization:** `patients.channel.manage`. **Concurrency:** booking and cancellation hold the grant row
  `FOR SHARE`; revocation takes `FOR UPDATE`. **Acceptance:** AC-IDN-02.

### FR-IDN-03 Public booking identity resolution
- **Workflow:** after OTP, the server resolves a record from the phone's active grants and the typed name; it never
  renames or merges a record and never returns names, counts or the existence of other records. Ambiguity creates a
  `provisional` record (after phone-sharing activation) or attaches to the sole record and opens a review case
  (before it).
- **Errors:** existing OTP and booking codes only; the response shape is identical for every outcome.
- **Authorization:** OTP proof. **Concurrency:** challenge row lock → phone lock; concurrent verifications of one
  phone and name yield one record. **Acceptance:** AC-IDN-03.

### FR-IDN-04 Explicit patient selection in staff booking
- **Fields:** `patientId` (O in the API for compatibility, always sent by the new UI) or `createNewPatient` (O);
  "allow this phone to manage the booking" (O).
- **Workflow:** staff search, pick or register the patient, then book. A request without `patientId` keeps today's
  behaviour only when exactly one record holds the phone.
- **Errors:** `409 patients.selection_required` (no names in the problem), `409 patients.record_merged`,
  existing booking codes.
- **Authorization:** `appointments.manage`. **Concurrency:** existing staff-booking transaction and lock order; the
  historical idempotency fingerprint stays byte-identical for requests without the new fields.
- **Acceptance:** AC-IDN-04.

### FR-IDN-05 Identity verification and appointment subject
- **Fields:** in-person patient confirmation: method (D: `in_person_patient_confirmation`), confirmed name, exact DOB
  and sex (M), note (O), actor/time (D); no identity document data (002C-V design, DEC-034).
  Appointment subject: subject patient id (M), reason (M when it differs from the booking record).
- **Workflow:** (**002C-V**) a doctor or clinic_admin confirms in person the name, exact DOB and sex the patient states;
  `verified` means this operational confirmation, not legal identity; (**003**) clinical writes require `verified`
  if the dentist approves that meaning (OD-VER-08).
  (**002B**) while confirmed or checked in, staff may record who the appointment is actually for; the booking record id
  never changes.
- **Validation:** subject changes only while the appointment is `confirmed` or `checked_in`.
- **Errors:** `409 patients.identity_not_verified`, `409 booking.subject_not_changeable`, `412`.
- **Authorization:** confirmation `patients.identity.attest` (doctor, clinic_admin; planned); `appointments.subject.assign`.
- **Concurrency:** patient row, then appointment row `FOR UPDATE`; append-only history.
- **Acceptance:** AC-IDN-05.

### FR-IDN-06 Self-service ownership for legacy and new bookings
- **Workflow:** lookup/cancel need reference + fresh proof; the proof's phone must hold an active grant, issued no
  later than the proof, for the appointment's booking record. All DEC-022 rules (6 hours, versions, replay, 404
  equivalence, no creation or rename) are unchanged, except (proposed, Issue #41) that a cancellation receipt answers a
  proof other than the one that committed it only while that proof holds such a grant (IDENTITY §5).
- **Errors:** existing codes; `404 booking.manage_booking_not_found` for every ownership failure.
- **Concurrency:** grant checked inside the cancellation transaction. **Acceptance:** AC-IDN-06.

### FR-IDN-07 Phone change, reassignment and revocation
- **Workflow:** after in-person identity check: add the new contact and grant; end the old contact; revoke the old
  grant (default) or keep it with a reason (still shared). Reassignment to another person revokes it. Effective for
  outstanding proofs immediately; a committed idempotent replay still answers the proof that committed it
  (IDENTITY §5).
- **Errors:** `412`, `409 patients.grant_conflict`. **Authorization:** `patients.channel.manage`.
- **Concurrency:** grant row lock. **Acceptance:** AC-IDN-07.

### FR-IDN-08 Legacy migration, quarantine and reconciliation
- **Fields:** review case kind, status, declared name (S), resolution and actor (D).
- **Workflow:** the migration keeps ids and references, backfills numbers, contacts and one grant per existing phone,
  and marks every legacy record `unverified`, a clinical hold (stored data cannot prove which family member a legacy
  booking was for). Detectable signals open review cases. Staff reconcile them; `quarantined` blocks clinical writes
  and new grants but not existing booking self-service unless a grant is revoked.
- **Validation:** dry-run report before apply; post-migration counts must match.
- **Errors:** `409 patients.quarantined`. **Authorization:** `patients.identity.verify`.
- **Concurrency:** resolution is versioned and audited. **Acceptance:** AC-IDN-08.

---

## 5. Medical history

### FR-MH-01 Versioned history items
- **Fields:** category (M): condition (diabetes, hypertension, cardiovascular, kidney, liver, respiratory, bleeding
  disorder, epilepsy, immune disorder, other), drug allergy, material allergy, current medication, pregnancy,
  surgery/hospitalization, smoking, family history, dental history, note. Per revision: presence (M), source (M),
  clinical date (M), details such as substance/reaction, medication name and dose **as free text** (O), onset (O),
  clinician and recording time (D). All **S**.
- **Workflow:** add an item; every change appends a revision; "stopped" or "resolved" is a new revision;
  `entered_in_error` needs a reason.
- **Validation:** allergy needs a substance or an explicit "no known allergies" assertion; medication needs a name;
  pregnancy is recorded only when the clinician judges it relevant `[CL]`.
- **Errors:** `400 clinical.invalid_request`, `412`, `409 patients.identity_not_verified`.
- **Authorization:** `clinical.read` / `clinical.write`. **Concurrency:** item version.
- **Acceptance:** AC-MH-01.

### FR-MH-02 Presence, source and "not recorded"
- Presence is `present`, `absent` or `unknown`. A category with no item is shown as **"not recorded"**, which is never
  displayed as "none" or "no allergies". Source: `patient`, `guardian`, `document`, `clinician_observation`, `import`.
- **Validation:** a negative assertion needs an explicit entry. Contradiction (a "no known allergies" assertion while a
  present allergy exists) is refused `409 clinical.history_conflict`.
- **Authorization/concurrency:** as FR-MH-01, under a patient-category lock. **Acceptance:** AC-MH-02.

### FR-MH-03 Alerts and precautions
- **Fields:** alert flag (O), alert text and precaution (M when flagged, S), set by clinician (D).
- **Workflow:** only a clinician sets or clears an alert. Active alerts show on the profile, encounter, odontogram,
  plan and prescription screens for authorized doctors. The system infers nothing.
- **Errors:** if alerts fail to load, the screen shows a blocking "alerts unavailable" warning, never an empty banner.
- **Authorization:** `clinical.read`; receptionists receive no alert, count or hint.
- **Concurrency:** item version; screens reload alerts before finalize/issue. **Acceptance:** AC-MH-03.

### FR-MH-04 History review acknowledgement
- **Fields:** reviewing doctor, time, ids of the reviewed revisions (all D). **Workflow:** a doctor records "reviewed";
  it snapshots revision ids. Any later change shows "changed since last review". Patient acknowledgement signatures
  are consents (FR-CON-02).
- **Errors:** `412 clinical.history_changed` when the snapshot is stale. **Authorization:** `clinical.write`.
- **Concurrency:** snapshot comparison in the transaction. Append-only. **Acceptance:** AC-MH-04.

---

## 6. Encounters

### FR-ENC-01 Draft encounter
- **Fields:** patient (M), doctor (D from link), encounter date (M), appointment (O), chief complaint (M to finalize),
  history, examination, notes, instructions, outcome (O, S).
- **Workflow:** create draft → save repeatedly → finalize or discard. Drafts are visible to clinical readers, clearly
  labelled, and excluded from the official chart. A draft with an issued prescription cannot be discarded
  (`409 clinical.encounter_in_use`).
- **Validation:** date not in the future; standalone visits are allowed.
- **Errors:** `409 clinical.encounter_exists` (an appointment already has a live encounter),
  `409 patients.identity_not_verified`, `412 clinical.version_mismatch`.
- **Authorization:** `clinical.write`, own drafts only. **Concurrency:** version; unique live encounter per
  appointment. **Acceptance:** AC-ENC-01.

### FR-ENC-02 Appointment linkage
- **Rules:** the appointment's doctor equals the encounter's doctor; the encounter patient's canonical id equals the
  canonical appointment subject; without a recorded subject it must equal the booking record's canonical id **and** the
  clinician must attest the match. Draft linking needs status `checked_in`, `in_progress` or `completed`.
- Linking never changes appointment status, and completing an appointment never finalizes anything.
- **Errors:** `409 clinical.patient_mismatch`, `409 clinical.doctor_mismatch`,
  `409 clinical.appointment_not_linkable`, `404 clinical.appointment_not_found`.
- **Authorization:** `clinical.write`. **Concurrency:** appointment row share-locked through the Booking contract in
  the same transaction. **Acceptance:** AC-ENC-02.

### FR-ENC-03 Finalization and immutability
- **Workflow:** the authoring doctor reviews alerts and finalizes. The version becomes immutable, including all child
  rows. A linked appointment must be `in_progress` or `completed` (states from which cancellation and no-show are
  impossible), and every FR-ENC-02 rule is checked again inside the finalizing transaction.
- **Validation:** chief complaint and at least one of examination, diagnosis, procedure or note `[CL]` (OD-CL-04).
- **Errors:** `409 clinical.finalized_immutable`, `409 clinical.appointment_not_linkable`, `422 clinical.incomplete`.
- **Authorization:** `clinical.finalize`, own draft. **Concurrency:** idempotency key + version; database triggers
  refuse any change to final rows. **Acceptance:** AC-ENC-03.

### FR-ENC-04 Amendment
- **Fields:** reason (M, S), new content, amending doctor and time (D).
- **Workflow:** open an amendment draft copied from the latest final version → edit → finalize as version n+1. All
  versions stay readable; the latest is marked current; the appointment link cannot change.
  `entered_in_error` is an amendment that voids the encounter's clinical effect without hiding that it existed.
- **Errors:** `400 clinical.amendment_reason_required`, `409 clinical.draft_exists`, `403`.
- **Authorization:** `clinical.amend`, authoring doctor (OD-AUTH-06). **Concurrency:** one draft version per
  encounter (unique index). **Acceptance:** AC-ENC-04.

### FR-ENC-05 Clinical content: vitals, diagnoses, procedures, follow-up
- **Fields:** vitals (O, S): blood pressure, pulse, temperature, other, with units; diagnoses (O, S): free text,
  optional tooth/surfaces, optional code (coding system deferred); performed procedures (O, S): description (M),
  teeth/surfaces (O), outcome (O), plan item (O, added with treatment plans); follow-up recommendation (O), which
  creates an FR-FU-01 item on finalization once follow-ups exist (until then it is recorded text only).
- **Validation:** technical numeric bounds only; **no** normal ranges, flags or interpretation. Each diagnosis and
  procedure has a stable key carried across amendments.
- **Errors:** `400 clinical.invalid_request`, `400 clinical.invalid_tooth` / `.invalid_surface`.
- **Authorization:** `clinical.write`. **Concurrency:** saved with the version. **Acceptance:** AC-ENC-05.

---

## 7. Odontogram and periodontal chart

### FR-ODO-01 Dentition, teeth and surfaces
- FDI notation. Permanent 11–18, 21–28, 31–38, 41–48; primary 51–55, 61–65, 71–75, 81–85; mixed dentition shows
  both sets and records each tooth's presence individually. Supernumerary teeth: free-text note until decided
  (OD-CL-02).
- Surfaces: M, D, B (buccal/facial), L (lingual/palatal), O (posterior only), I (anterior only) `[CL]`.
- **Errors:** `400 clinical.invalid_tooth`, `400 clinical.invalid_surface`.
- **Authorization:** `clinical.read`. **Concurrency:** n/a. **Acceptance:** AC-ODO-01.

### FR-ODO-02 Observed findings and history
- **Fields:** finding key (D), tooth (M), surfaces (O), type (M): caries, restoration, missing, extracted, unerupted,
  root canal, crown, bridge (abutment/pontic with group), implant, fracture, impaction, other (text); assertion
  `present` | `resolved` | `entered_in_error` (M); note (O). All **S**.
- **Workflow:** recorded inside an encounter version (a charting-only visit is a standalone encounter). Several
  simultaneous findings per tooth are allowed. Current chart = latest finalized assertion per finding key; history by
  encounter is retained.
- **Validation:** surface-level types need surfaces; a bridge needs ≥ 2 teeth in one group. Clinically unusual
  combinations (for example `missing` plus `caries`) warn but do not block `[CL]`.
- **Errors:** `400`, `409 clinical.finalized_immutable`. **Authorization:** `clinical.write`.
- **Concurrency:** encounter version. **Acceptance:** AC-ODO-02.

### FR-ODO-03 Observed, planned and completed are separate
- Observed = tooth findings; planned = treatment-plan items; completed = performed procedures in finalized
  encounters. The chart shows them as distinct layers. Completing a procedure never creates, resolves or edits a
  finding; the clinician records the new observation.
- **Errors:** none. **Authorization:** `clinical.read`. **Concurrency:** projection. **Acceptance:** AC-ODO-03.

### FR-ODO-04 Corrections
- Corrections follow FR-ENC-04. The current chart reflects the latest version; a "chart as of date" view shows what
  was recorded then, including superseded entries labelled as such.
- **Authorization:** `clinical.amend`. **Concurrency:** as amendments. **Acceptance:** AC-ODO-04.

### FR-PER-01 Periodontal measurements
- **Fields:** exam date (M), encounter (M), per tooth: sites MB, B, DB, ML, L, DL with probing depth (O), recession
  (O), bleeding on probing (O); per tooth: mobility grade (O), furcation grade (O). All **S**.
- **Workflow:** keyboard-first entry inside an encounter. An empty value means **not measured**, never zero.
- **Validation:** whole millimetres within provisional technical bounds; sign convention for recession, mobility and
  furcation scales and any attachment-level calculation are **not fixed** until the dentist approves them (OD-CL-01).
  Until then the feature is disabled: `503 clinical.periodontal_not_configured`.
- **Authorization:** `clinical.write`. **Concurrency:** encounter version. **Acceptance:** AC-PER-01.

### FR-PER-02 Comparison
- Compare two finalized exams of the same patient cluster, site by site with differences; unmeasured values show as
  such; no automated staging, grading or advice. **Errors:** `404`, `400 clinical.invalid_request` (different
  conventions version). **Authorization:** `clinical.read`. **Concurrency:** read-only. **Acceptance:** AC-PER-02.

---

## 8. Imaging and documents

Storage and threat design: [ARCHITECTURE §7](ARCHITECTURE.md#7-attachment-storage) and
[SECURITY](SECURITY_AND_PRIVACY.md).

### FR-ATT-01 Upload and linking
- **Fields:** file (M, S), category (M): panoramic, periapical, bitewing, CBCT, intraoral photo, before photo, after
  photo, lab report, referral, document PDF, signed consent; patient (M); encounter, teeth, treatment plan, consent
  (O links); capture date (O); description (O, S).
- **Workflow:** create metadata → stream file → validate → quarantine → scan → available.
- **Validation:** every linked object must belong to the same patient cluster (database composite keys). Links can be
  added or ended, never silently rewritten.
- **Errors:** `409 clinical.patient_mismatch`, `413 attachments.too_large`, `415 attachments.type_not_allowed`,
  `422 attachments.quota_exceeded`, `503 attachments.not_configured`.
- **Authorization:** `clinical.attachments.write`. **Concurrency:** idempotency key; upload finalizes once.
- **Acceptance:** AC-ATT-01.

### FR-ATT-02 Validation, quarantine and malware scan
- Type decided from content, not name or declared type. Proposed allow-list: JPEG, PNG, PDF, DICOM. Archives, HTML,
  SVG, executables and macro documents are refused. Nothing is readable before a clean scan. No scanner, scanner error
  or timeout leaves the file unavailable (**fail closed**).
- **Errors:** `503 attachments.scanner_unavailable`, status `rejected`, `409 attachments.not_available`.
- Size and quota values have **no code default** (OD-ST-02). **Authorization:** as FR-ATT-01.
- **Concurrency:** one scan result transition per object. **Acceptance:** AC-ATT-02.

### FR-ATT-03 Private storage, integrity and encryption
- Metadata in PostgreSQL (no base64 content); content behind a storage abstraction with random opaque keys, SHA-256,
  size, encryption key id. No public or pre-signed URL. Objects are immutable. Provider and key management are open
  (OD-ST-01); without them uploads are disabled.
- **Errors:** `503 attachments.storage_unavailable`; `500` problem + integrity alert on hash mismatch, no bytes sent.
- **Authorization:** n/a (internal). **Concurrency:** write-once keys. **Acceptance:** AC-ATT-03.

### FR-ATT-04 Preview and download
- Streamed through the API after a per-object permission and patient-scope check and an audit row. Safe headers;
  server-generated, metadata-stripped image previews; PDF and DICOM are download-only in the first release.
- **Errors:** `404 attachments.not_found`, `409 attachments.not_available`, `403`.
- **Authorization:** `clinical.attachments.read`. **Concurrency:** read-only.
- **Acceptance:** AC-ATT-04.

### FR-ATT-05 Failure, cleanup, removal, backup and restore
- Interrupted uploads and orphan objects are cleaned by an audited job; metadata whose object is missing raises an
  alert and is never silently deleted. Staff "removal" marks `entered_in_error` with a reason (hidden by default, kept).
  Physical deletion only under an approved retention policy. Backups cover database, objects and keys; restore is
  verified by hash.
- **Authorization:** removal `clinical.amend`. **Concurrency:** attachment version. **Acceptance:** AC-ATT-05.

### FR-ATT-06 DICOM preservation
- Original DICOM bytes are stored unmodified (headers contain personal data, so they stay encrypted and protected),
  with optional study grouping. No viewer, anonymization, conversion or large multi-file CBCT upload in the first
  release (OD-ST-03). **Authorization/concurrency:** as above. **Acceptance:** AC-ATT-06.

---

## 9. Treatment plans

### FR-TP-01 Versioned plans and items
- **Fields:** plan title (M), patient (M); item: description (M, S), teeth/surfaces (O), priority (O), sequence (M),
  proposed sessions (O, ≥ 1), assigned doctor (M), note (O, S).
- **Workflow:** several plans per patient. A version is editable while `draft`; `propose` freezes it; changes create a
  new version. Items keep a stable item key across versions.
- **Errors:** `409 plans.version_frozen`, `412 plans.version_mismatch`.
- **Authorization:** `clinical.write`, plan author or assigned doctor. **Concurrency:** one draft version per plan.
- **Acceptance:** AC-TP-01.

### FR-TP-02 Acceptance and rejection
- **Fields:** item(s) (M), decision `accepted` | `rejected` | `withdrawn` (M), decider `patient` | `guardian` (M,
  guardian relationship), reason (M for rejected/withdrawn), consent (O).
- Decisions are append-only and tied to the version decided. A later version that changes an item shows it
  `pending decision`. **Errors:** `409 plans.not_proposed`, `412`. **Authorization:** `clinical.write`.
- **Concurrency:** plan version. **Acceptance:** AC-TP-02.

### FR-TP-03 Appointment links and sessions
- Link or unlink appointments (same patient subject, same canonical cluster) to items; links are history, not
  progress. **Errors:** `409 clinical.patient_mismatch`. **Authorization:** `clinical.write`.
- **Concurrency:** Booking share lock. **Acceptance:** AC-TP-03.

### FR-TP-04 Progress, completion and cancellation
- Progress derives from finalized performed procedures referencing the item. A clinician explicitly marks an item
  completed (needs ≥ 1 such procedure) or cancelled (reason M). **Attendance never changes progress.** If an amendment
  voids the supporting procedure, the item is flagged for review. No prices, invoices or balances.
- **Errors:** `409 plans.invalid_state_transition`, `422 plans.no_recorded_procedure`.
- **Authorization:** `clinical.write`. **Concurrency:** item version. **Acceptance:** AC-TP-04.

---

## 10. Prescriptions

Disabled in production until legal and professional approval (OD-LEG-04): `503 prescriptions.not_enabled`.

### FR-RX-01 Draft and issue
- **Fields:** patient, doctor (D), encounter (M), lines: medication (M), strength (O), dosage (M), route (M),
  frequency (M), duration (M), instructions (O) — all clinician-entered free text, **S**. Issue time, number and
  snapshot (D).
- **Workflow:** draft → review with active allergies and current medications visible → issue. The issued record
  snapshots patient, doctor, lines and the allergy list shown (including "not recorded"). The encounter must be a
  draft or finalized (not discarded or voided); voiding it later flags its prescriptions for the doctor's decision.
- **Errors:** `409 prescriptions.already_issued`, `412`, `422 prescriptions.incomplete`.
- **Authorization:** `clinical.prescribe`, encounter's doctor. **Concurrency:** idempotent issue; immutable after.
- **Acceptance:** AC-RX-01.

### FR-RX-02 Printable Arabic PDF
- Generated once from the snapshot, stored as an immutable object with hash; correct Arabic shaping and bidirectional
  text with Latin digits. Library and font are open (OD-RX-01). Layout and mandatory legal fields need approval.
- **Errors:** `503 prescriptions.document_unavailable` (the issued record stays valid; retry generation).
- **Authorization:** `clinical.prescribe` or `clinical.print`; audited. **Concurrency:** one stored document per
  prescription. **Acceptance:** AC-RX-02.

### FR-RX-03 Cancel and replace
- Reason (M). Cancel never deletes; a replacement is a new prescription linked with `replaces`. Cancelled documents are
  marked cancelled wherever shown or reprinted.
- **Errors:** `409 prescriptions.invalid_state_transition`. **Authorization:** `clinical.prescribe`, issuing doctor.
- **Concurrency:** version. **Acceptance:** AC-RX-03.

### FR-RX-04 No automated clinical advice
- Allergies and alerts are displayed. The system never selects drugs, suggests doses, checks interactions, or states
  that a prescription is safe. **Errors:** if allergies cannot load, issuing is blocked
  (`503 clinical.temporarily_unavailable`). **Authorization:** as FR-RX-01. **Concurrency:** issue re-reads history
  and requires its current revision stamp (`412 clinical.history_changed`). **Acceptance:** AC-RX-04.

---

## 11. Timeline

### FR-TL-01 Authorized patient timeline
- **Sources:** appointments and status changes, encounters and amendments, medical-history changes, odontogram and
  periodontal entries, procedures, plan decisions and progress, prescriptions, files, consents, follow-ups.
- **Workflow:** filter by type and date; newest first; opaque cursor; `limit` 1–50; stable order by
  (occurred at, source rank, id).
- **Rules:** items the caller may not read are removed **at the source**: no counts, placeholders, totals or gaps that
  reveal them. Receptionists see appointment, follow-up scheduling and demographic events only.
- **Errors:** `400 clinical.invalid_cursor`; a failed source returns `503` for the page, never a silently partial
  history.
- **Authorization:** per item type. **Concurrency:** keyset; new items never duplicate or skip older ones already
  paged. **Acceptance:** AC-TL-01.

---

## 12. Consents

No legal text or signature method is authored here `[LEGAL]`. Production use needs approved templates.

### FR-CON-01 Versioned templates
- **Fields:** key (M), kind (M): medical-history acknowledgement, treatment/procedure, guardian, clinical photography;
  language (M), title and body (M), status `draft` | `approved` | `retired`, approver and date (M to approve).
- Approved versions are immutable. **Errors:** `409 consent.template_not_approved`, `409 consent.version_frozen`.
- **Authorization:** `consent.templates.manage`. **Concurrency:** version. **Acceptance:** AC-CON-01.

### FR-CON-02 Record a consent
- **Fields:** patient (M), template version (M), signer `patient` | `guardian` (M, guardian relationship), method (M:
  signed paper scan initially), signed date (M), plan/procedure/encounter (O), attachment (M for paper), witness (O).
- **Errors:** `409 clinical.patient_mismatch`, `422 consent.evidence_required`,
  `422 consent.guardian_relationship_required`. **Authorization:** `consent.record`.
- **Concurrency:** idempotency key. **Acceptance:** AC-CON-02.

### FR-CON-03 Withdraw and replace
- Append-only events with reason and time; the original and its evidence stay. Withdrawal is shown wherever the consent
  is relied on. Its legal effect is not decided by the system. **Errors:** `409 consent.invalid_state_transition`.
- **Authorization:** `consent.record`. **Concurrency:** version. **Acceptance:** AC-CON-03.

### FR-CON-04 Print summary
- Printable list of a patient's consents with status, template version and dates; audited as `print`.
- **Authorization:** `clinical.print`. **Concurrency:** snapshot. **Acceptance:** AC-CON-04.

---

## 13. Follow-ups and import

### FR-FU-01 Follow-up list and scheduling link
- **Fields:** patient, source encounter (D), recommended date or window (M), clinical reason (O, S), scheduling label
  (M, non-clinical), status `open` | `scheduled` | `completed` | `dismissed` (D), linked appointment (O), dismissal
  reason (M to dismiss).
- **Workflow:** doctor recommends; staff book through the existing staff booking flow and link it. If the linked
  appointment is cancelled or no-show, the follow-up returns to the open list. Completion is explicit.
- **Rules:** reception sees due date and label only.
- **Errors:** `409 clinical.patient_mismatch`, `409 followups.invalid_state_transition`.
- **Authorization:** `followups.manage` (staff), `clinical.write` (create/clinical reason).
- **Concurrency:** version; one active appointment link. **Acceptance:** AC-FU-01.

### FR-FU-02 Reminders
- Off until the owner approves provider, content, timing and consent (OD-NOT-01). Then: outbox events with ids only,
  delivered through the Notifications contract, with no clinical content in the message.
- **Errors:** none (not sent is never reported as sent). **Authorization:** policy configuration by owner.
- **Concurrency:** at-least-once with de-duplication. **Acceptance:** AC-FU-02.

### FR-IMP-01 Import dry run
- **Fields:** spreadsheet (UTF-8 CSV first) with a column mapping; paper records enter as attachments plus manual entry
  with source `import`/`document`.
- **Workflow:** upload → validate → report per row: valid, invalid (field names), duplicate candidates, conflicts.
  Writes nothing to patient or clinical tables. **Synthetic data only** until real import is separately approved.
- **Errors:** `400 import.invalid_file`, `413`, `503 import.not_enabled`.
- **Authorization:** `import.run` (candidate details also need `patients.read`). **Concurrency:** batch fingerprint.
  **Acceptance:** AC-IMP-01.

### FR-IMP-02 Reconciliation and apply
- Every ambiguous row needs an explicit decision (create, link to existing, skip). Apply uses the reviewed plan
  fingerprint, is idempotent, records provenance, creates `unverified` records, never overwrites existing data, and
  never finalizes clinical content automatically.
- **Errors:** `409 import.plan_changed`, `422 import.unresolved_rows`. **Authorization:** `import.run` plus
  `patients.write`; clinical rows also need `clinical.write`. **Concurrency:** one applier per batch.
  **Acceptance:** AC-IMP-02.
