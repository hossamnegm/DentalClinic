# EDHR-002C-V — In-person patient confirmation and guardian authority (V-1 merged; V-2 in review; activation off)

**Implementation status (2026-12-28, DEC-035):** V-1 backend is merged in #53, with its follow-up fixes in #54
(`main` `c0334bc`). The owner instructed merged-version testing, Issue #49 tracking updates and V-2 UI implementation.
V-2 is implemented for Draft review; verification results and pending browser/database checks are in
[V2_VALIDATION](V2_VALIDATION.md). G-1/G-2 and EDHR-003 remain deferred under their existing decisions.

**Approval attribution:** the owner stated that dentist and counsel approvals were both given. Their professional
names and written records remain undocumented in the supplied project record (§8.0). The dated decision tables below
retain that history. The new owner instruction authorizes the V-2 implementation scope; activation and production
authorization remain separate.

The confirmation gate remains off outside automated tests. No relationship carries authority, no DOB-based access
rule exists, and phone sharing stays off.

**What "confirmation" means.** In-person patient confirmation is an operational check that the selected record belongs
to the person being treated: the patient (§2.2) states their full name, exact date of birth and sex, and an authorized
doctor or clinic_admin confirms that they match the record. It reduces patient identification errors and leaves an
auditable history. It is **not** legally certified identity verification: no government identity document is
required, inspected or recorded. The internal identifiers keep the words "verify"/"verification" (status `verified`,
table `patient_identity_verifications`, permission `patients.identity.attest`); in this design they always mean
in-person patient confirmation.

Related: [REQUIREMENTS FR-IDN-05, FR-PAT-03/04/10, FR-CON-02](REQUIREMENTS.md),
[ACCEPTANCE_CRITERIA](ACCEPTANCE_CRITERIA.md) (deferred AC-IDN-05, AC-PAT-03/04/10),
[IDENTITY_AND_MIGRATION](IDENTITY_AND_MIGRATION.md), [DATABASE_DESIGN](DATABASE_DESIGN.md),
[ROLES_AND_PERMISSIONS](ROLES_AND_PERMISSIONS.md), [ROLLBACK_RUNBOOK](ROLLBACK_RUNBOOK.md), DEC-031…033.

## 1. Starting point (verified in source at `f202ff3`)

| Area | Today |
|---|---|
| `patients.identity_status` | `unverified` (default, every legacy and staff-registered record), `provisional` (public booking after activation), `quarantined` (staff action on a review case; cannot be lifted). CHECK `ck_patients_identity_status` refuses `verified` |
| Transitions | `unverified`/`provisional` → `quarantined` only. Nothing reaches `verified` |
| Demographics | `date_of_birth` + `dob_precision` (`exact`/`estimated`, both or neither, ≥ 1900-01-01, never after the clinic-local date); no `sex`, occupation or national id column |
| Revisions | `patient_revisions` append-only; the database refuses a demographic or status change without the revision of the same version |
| Relationships | `patient_relationships`: kinds `parent`, `guardian`, `spouse`, `child`, `sibling`, `emergency`, `other`; labels only; no authority or validity columns; ended, never deleted |
| One-way markers | `identity_markers`: `phone_sharing_activation`, `first_name_correction`, and `first_formal_verification` (**reserved, never written**) |
| Permissions | `patients.identity.verify` (name correction, quarantine, review queue; **no** verification) held by `clinic_admin`, `receptionist`, `doctor`; `patients.write` same three; `patients.archive` clinic_admin + doctor; `patients.merge` doctor; `owner` none |
| Booking | Never reads identity status except quarantine (public booking after activation, staff booking outcome `RecordQuarantined`). Grants, proofs, subjects unrelated to identity status |

**Phone ownership is not identity.** An OTP proves control of a phone a moment ago; a channel grant lets that phone
self-serve bookings for one record. In-person confirmation records that staff confirmed, face to face, that the
record's name, date of birth and sex are those of the person in front of them. Neither implies the other, and this
design changes neither OTP, proofs nor grants. A phone number, OTP, booking reference, check-in or a future QR code
(backlog Issue #51, §2.8) is a **lookup or booking mechanism only** and never confirms a patient.

## 2. In-person patient confirmation

### 2.0 Terminology

| Internal status | Meaning | Arabic label (UI) |
|---|---|---|
| `unverified` | Details not confirmed in person | لم يتم تأكيد بيانات المريض |
| `provisional` | Record created by public booking, awaiting staff review | ملف مؤقت |
| `verified` | Name, exact DOB and sex confirmed in person by an authorized staff member. **Does not** mean a government document was inspected or legal identity was certified | تم تأكيد بيانات المريض |
| `quarantined` | Record isolated for review; cannot be confirmed or lifted in this milestone | ملف معزول للمراجعة |

Record numbers, patient ids, references and booking compatibility are unchanged.

### 2.1 States and transitions

`identity_status` stays the single summary column; the authoritative evidence is an append-only event table (§4).

| From → to | Trigger | Permission | Notes |
|---|---|---|---|
| `unverified` → `verified` | Confirm | `patients.identity.attest` (new) | Requires the confirmation gate (§4.2) and the required fields (§2.3) |
| `provisional` → `verified` | Confirm | same | Closes no review case automatically; staff resolve the case separately |
| `verified` → `unverified` | Revoke (reason) | same | Evidence stays; the record must be confirmed again. Always `unverified`, also for a record that was `provisional` before |
| `verified` → `quarantined` | Quarantine (002B action) | `patients.identity.verify` **and** `patients.identity.attest` | The same transaction appends a revocation event with reason `quarantined` (§2.4) |
| `quarantined` → anything | — | — | Not possible: quarantine cannot be lifted in this milestone (OD-VER-07) |
| any → `verified` on an `archived` or `merged` record | — | — | Refused (OD-VER-T5): reactivate first; a merged record answers `409 patients.record_merged` with the canonical id |

Nothing else reaches `verified`: registration, booking (staff or public), OTP, check-in, appointment subject
assignment, relationship changes, the 002B name correction, review-case resolution, merge, reversal and archive never
confirm a patient. The database enforces this: `verified` needs a confirmation event of the same version (§4.2.1).

**Rejection (identity mismatch).** When the in-person check shows that the person does not match the record and the
difference cannot be fixed at the desk (for example the patient's stated details differ in a way that suggests a
different person or a mixed record), the doctor or clinic_admin records a rejection: a `rejected` event with a reason
code (`details_mismatch`, `different_person`, `other` with note), a revision, and, in the same transaction, an open
review case of the new kind `verification_mismatch` (OD-VER-06, approved; one open case per record, deduplicated by the
existing `review_cases` mechanism, a repeat increments `occurrences`). The status is unchanged. A simple typo on an
unconfirmed record is not a rejection: staff correct it through the demographics edit and then confirm.

**Correction of a confirmed record.** Name, DOB, DOB precision and sex of a `verified` record are *locked* against the
ordinary demographic edit (`409 patients.identity_field_locked`). A change goes through a "confirmed correction":
`patients.identity.attest`, mandatory reason, and a new `corrected` event of the corrected values in the same
transaction (AC-PAT-10). Earlier events stay unchanged. The 002B name correction on a `verified` record follows the
same rule (§2.4). DOB and sex can never be cleared on a `verified` record, and the precision stays `exact`
(AC-PAT-03). Address, email and contacts stay ordinary edits.

### 2.2 Workflow, method and evidence (owner preference OD-PAT-02b; professional approval pending)

Routine workflow:

1. The patient arrives at the clinic.
2. Staff find the record by phone number, record number or booking reference (existing lookup and directory).
3. The patient states their full name, exact date of birth and sex.
4. A doctor or clinic_admin compares them with the selected record and, if they match, confirms in person. If the
   stored details are incomplete (no sex, no DOB, estimated DOB) or contain a simple error, staff first update them
   through the ordinary demographics edit (a separate, revised action), then confirm.
5. The system records the event: actor, time, confirmed values and method.

| Field | Design | Data minimization |
|---|---|---|
| `method` | One value: `in_person_patient_confirmation`. The column and CHECK allow later methods only through a migration and a recorded decision | — |
| Identity documents | **Not required, not requested, not recorded.** No national id number, passport number, document type, document photograph or upload. There is no `document_type` column | Any legally required exception needs qualified professional approval and a separate change (OD-VER-04) |
| `note` | Optional, ≤ 300 characters (required for rejection reason `other`); the UI warns "do not enter identity document numbers" | Personal data class S; never logged |
| Confirmed values | Snapshot of the name, DOB, precision and sex that staff confirmed | Kept with the event (immutable evidence) |
| `in_person_confirmed` | Must be `true`: the staff member states that the patient was present and stated the details | — |

**Who states the details.** Normally the patient. For a patient who cannot state them (a young child, an adult who
cannot communicate), the accompanying person states them and the note says so; this creates **no** guardian authority
and no relationship (§3.1). Whether that is acceptable is part of the pending professional review of OD-PAT-02b (§8.6).

### 2.3 Demographics (owner preferences OD-PAT-02a and OD-VER-03; professional approval pending)

| Field | At registration and ordinary edit | Before confirmation |
|---|---|---|
| Full name | Required (2–100 characters, existing rule) | Required; the stated name must match the record |
| Date of birth | Optional. Unknown stays unknown; `estimated` allowed. Never invented, never in the future (clinic-local date), not before 1900-01-01 | Required with precision `exact`. An `estimated` DOB is never converted silently: staff change it to the exact date through the demographics edit (a revised, visible action) before confirming. No "year only" precision |
| Sex | Optional; `NULL` = not recorded. Values `male`, `female` only; no default, never inferred from the name, no `unspecified` value | Required (`male` or `female`) |
| National id, passport, document data | Not collected | Not collected |
| Occupation | Not collected | Not collected (OD-PAT-03 legal part) |

Age is computed from the DOB at the clinic-local date and is never negative (null instead, DEC-033). Sex, DOB and age
drive **no** authorization, permission, booking or guardian rule, and no automatic clinical rule, dose or alert in this
slice.

**Recording sex.** In V-1, `sex` becomes an optional field of registration and of the ordinary demographics edit
(`patients.write`, revision `demographics`, same version rules as DOB). Recording it is **not** confirmation. The
confirm dialog shows the stored name, DOB, precision and sex read-only; the API refuses confirmed values that differ
from the record (OD-VER-T4, approved: demographic editing is separate from confirmation). The M4 directory guard is
extended so that `sex` is part of the "change needs its revision" and "merged record is frozen" column sets.

### 2.4 Authorized roles (OD-VER-01 and OD-VER-T1, approved by the owner)

A **new** permission `patients.identity.attest` (confirm, confirmed correction, revoke, reject) is granted to
**`doctor` and `clinic_admin` only**. `receptionist` and `owner` alone never hold it, and the existing
`patients.identity.verify` is **not** widened. Reading the confirmation history needs `patients.write` (like revisions).

Two 002B actions also need it when the record is `verified`, because they would otherwise let a receptionist change
confirmed fields or remove confirmation:

| Action on a `verified` record | Needs | Otherwise |
|---|---|---|
| 002B name correction | `patients.identity.verify` and `patients.identity.attest`, and it is a confirmed correction (new `corrected` event) | `403 patients.identity_attest_required` |
| 002B quarantine | `patients.identity.verify` and `patients.identity.attest`; appends the revocation in the same transaction | `403 patients.identity_attest_required` |

On records that are not `verified`, both actions keep their 002B behaviour and holders (receptionists included). The
check runs after the row lock inside the transaction, because only then is the status known. No record is `verified`
today, so this changes no existing behaviour.

### 2.5 Records in special states

| Record | Confirm / reject | Revoke | Notes |
|---|---|---|---|
| `active` + `unverified`/`provisional` | yes | — | |
| `active` + `verified` | `409 patients.identity_already_verified` | yes | Confirmed correction instead of confirming again |
| `archived` | `409 patients.record_archived` | yes | Revocation must stay possible to remove trust; archiving keeps the status and every event |
| `merged` (source) | `409 patients.record_merged` | `409 patients.record_merged` | Its events stay visible on its own history |
| `quarantined` | `409 patients.record_quarantined` | — | Already not confirmed |

**Merge.** Confirmation never transfers through a merge or a canonical pointer: the target keeps its own status and
events; a `verified` source stays `verified` but frozen while merged, and its events stay on its own id. The merge
preview shows each side's status and flags differing confirmed name, DOB or sex. Until OD-VER-05 (dentist + owner) is
decided, the fail-closed rule stays: a merge is refused while both sides are `verified` with a different name, DOB,
precision or sex (`409 patients.merge_identity_conflict`); staff revoke one side's confirmation first, with a reason.
Reversal restores the source unchanged; no event moves. Merge and confirmation serialize on the patient row lock (merge
already locks rows `FOR UPDATE` in ascending id order under its global lock).

### 2.6 Compatibility (nothing widens)

Confirmation creates, changes or revokes no contact, channel grant, proof, receipt, appointment, appointment subject,
booking reference, patient id or record number. Public responses never contain identity status. Staff booking never
requires `verified`. The appointment subject (002B) keeps its own rules.

### 2.7 Downstream use: what `verified` may and may not prove

`verified` proves only that an authorized staff member confirmed name, exact DOB and sex in person. It is not legal
identity, does not prove who may consent for someone else, and creates no guardian authority. A downstream workflow may
rely on it only where its own approved requirement says that in-person confirmation is enough:

| Consumer | Current text | Change this design needs | Approval |
|---|---|---|---|
| AC-IDN-05 (002C-V part) | "Verification records method, DOB, sex and actor" | "In-person confirmation records method `in_person_patient_confirmation`, confirmed name, exact DOB, sex, actor and time; no identity document" | Covered by the V-1 gates (OD-PAT-02a/b, OD-VER-03) |
| AC-IDN-05 (003 part), FR-CLN gate | "Clinical write on an unverified record → 409" | Unchanged wording; meaning: a clinical write needs a record confirmed in person (`verified`) | OD-VER-08 (dentist) must approve **this** meaning; counsel answers whether any clinical workflow needs document-based identity (OD-LEG-01) |
| 005B consent, 006B prescriptions, patient access and copy requests (OD-LEG-05), import (006C) | Not built | Each states its own identity requirement; none may treat `verified` as legal identity or as authority to act for another person | Each slice's own legal and dentist decisions |

No downstream workflow silently replaces a formal identity requirement with this operational confirmation.

### 2.8 Future QR check-in (backlog only, not in V-1)

QR-based appointment lookup and check-in is a separate backlog item, Issue #51 (not scheduled). It is a lookup and
check-in mechanism only: a random, time-limited token tied to a confirmed booking, no demographics or clinical data in
the code, resolved only by an authenticated, authorized staff member, minimum check-in information shown, access and
check-in audited, booking-reference and phone lookup as fallbacks, and **never** a change of identity status. Expiry,
revocation and replay behaviour must be defined before it is scheduled. Nothing in V-1 depends on it.

## 3. Guardian authority

### 3.1 Relationship ≠ authority

`patient_relationships` stays exactly as built: a label (`guardian` included) with no effect. Legal authority is a
**separate** record, `guardian_authorities`, created only through its own workflow with evidence. Adding or ending a
relationship never creates, changes or ends an authority, and vice versa. Neither creates a contact, channel grant,
staff permission or portal access; a guardian's phone still needs the explicit 002B grant workflow.

### 3.2 Authority record (vocabulary from counsel, OD-LEG-02)

| Field | Proposal |
|---|---|
| Dependent | Patient id (M). Must be `active` or `archived`, not merged |
| Guardian | Either a patient record id **or** a name + phone (the guardian need not be a patient; no record is created for them) |
| Basis | Code from a counsel-approved list (placeholders only until approved; e.g. parent, court-appointed guardian). The database CHECK is created from the approved list; until then the table refuses every insert |
| Scope | Set of codes from an approved list (proposal: `booking_decisions`, `consent` for 005B, `clinical_information` for later). No scope = no reliance anywhere |
| Effective from / to | Dates in the clinic zone; `to` optional; `to ≥ from` |
| Guardian identity check | Vocabulary from counsel (OD-LEG-02b; pending, outside V-1). The patient confirmation of §2.2 is not reused automatically; no numbers or scans |
| Evidence of authority | Document type (counsel list) + optional note; no scan before 005A and OD-VER-04 |
| Actor, time, version, idempotency key | Derived |

Events (append-only): `created`, `revoked` (reason), `disputed` (reason), `dispute_resolved` (reason), `superseded`,
`review_required` (system reason: `merge`, `merge_reversal`, `guardian_identity_changed`, `dependent_identity_changed`),
`reconfirmed` (reason). Expiry is derived from `effective_to`, never a background job that rewrites rows. The
authority row itself (dependent, guardian, basis, scopes, dates, evidence) is immutable; a change is a revocation or
supersession plus a new authority.

**Reliance is computed, never stored.** An authority is *relied upon* only when all hold at the moment of use: not
revoked or superseded; the date is within `effective_from`…`effective_to`; basis and scope are on the approved lists; the
dependent record is not merged; a linked guardian record is not merged; no `review_required` event is open (not
followed by `reconfirmed`); and no dispute is open on **any** authority whose dependent is a record of the dependent's
current cluster (§3.4). Anything else is "not relied upon" and every consumer fails closed.

### 3.3 Rules

- **Multiple guardians**: allowed; each authority is independent. The system never ranks them.
- **Conflict or dispute**: a `disputed` event on any authority of a dependent marks **all** of that dependent's
  authorities "not relied upon" until resolved. Future consent (005B) refuses a guardian signer while any dispute is open.
- **Missing or unavailable guardian**: nothing in this slice blocks booking or registration; a later consumer (005B)
  fails closed (`422 consent.guardian_authority_required`) and staff follow the paper process counsel approves.
- **Age of majority**: no threshold in code. The system never ends authority automatically. If counsel provides a rule
  (OD-LEG-02a), a later change may add a **report** listing dependents whose verified exact DOB passes it, for staff
  review; ending authority stays a manual, reasoned action.
- **Adults lacking capacity, custody changes**: authority with the counsel-approved basis; same workflow.
- **Authorization boundary**: managing authorities needs a new permission `patients.guardianship.manage` (owner
  decision OD-GRD-01). Reading the active-authority summary needs `patients.read`; evidence needs `patients.write`.

### 3.4 Merge, reversal and identity changes

Principle: **legal authority never transfers, is never inherited and never widens through a canonical pointer or a
merge.** Each authority stays owned by the dependent and guardian record ids it was created with; its rows and events are
never moved or rewritten. Where the legally correct outcome is unknown, the authority is suspended (not relied upon)
until staff explicitly reconfirm it, and what a reconfirmation must contain is a pending legal decision (OD-LEG-02e).

| Situation | Proposed behaviour (fail closed) |
|---|---|
| **Dependent record merged** (it is the source) | Its authorities stay on the source id. The merged source makes them "not relied upon" (§3.2). They are not copied to the target. The merge appends `review_required` (`merge`) to every unrevoked authority whose dependent or linked guardian is any record of the source cluster **or the target cluster**, because the merged information may conflict. Whether such a merge is allowed at all is OD-GRD-M1 (recommended: allowed; the preview lists every affected authority and dispute; default until decided: **refused** with `409 patients.merge_guardian_authority_present`) |
| **Guardian's patient record merged** | Authorities naming it keep the original guardian id; the merged guardian record makes them "not relied upon". Nothing is re-pointed to the canonical guardian record. Staff record a new authority on the canonical guardian with fresh evidence, or reconfirm per OD-LEG-02e |
| **Authorities on source and target** | Never combined, ranked or deduplicated. The target's profile lists each cluster member's authorities labelled with the owning record number; only the target's own authorities can become relied upon again, after reconfirmation |
| **Disputes within a cluster** | A dispute open on any authority of any cluster member suspends reliance on every authority of every dependent in that cluster. Raising a dispute is allowed on a merged member (it only reduces trust); resolving one needs the owning dependent to be unmerged |
| **Merge reversal** | No authority or event moves. The reversal appends `review_required` (`merge_reversal`) to every unrevoked authority involving any record of the reversed merge (source cluster and target). After the reversal the restored source's authorities are computed again but stay suspended until reconfirmed |
| **Revoking an authority linked to a merged record** | Allowed (removing trust is always possible) with reason; the event stays with the authority. Creating, reconfirming or resolving a dispute on an authority whose dependent or linked guardian is merged: `409 patients.record_merged` with the canonical id |
| **Identity change of a guardian with a patient record** | In the same transaction, a revocation, confirmed correction or quarantine of the guardian record's identity appends `review_required` (`guardian_identity_changed`) to every unrevoked authority naming it. A name + phone guardian is immutable: a change is supersession plus a new authority with fresh evidence |
| **Identity change of the dependent** | Revocation, confirmed correction or quarantine of the dependent appends `review_required` (`dependent_identity_changed`) to its unrevoked authorities |
| **Concurrent merge and authority change** | Authority commands take the existing `patients.merge` advisory lock in **shared** mode, then lock the dependent and linked guardian rows `FOR UPDATE` in ascending id order. Merge and reversal take it exclusively (as today), so each authority command sees the merge either fully before or fully after; authority commands on different dependents do not block each other. Inserts are also refused by a trigger when the dependent or guardian row (share-locked) is merged |

Pending decisions raised here: OD-GRD-M1 (owner and counsel: may a record with authorities be merged), OD-LEG-02e
(counsel: what reconfirmation after a merge, reversal or identity change requires). Until both are approved, the
defaults above apply: merges of records with unrevoked authorities are refused, and suspended authorities stay
suspended.

### 3.5 Impact on later work

005B consent: a guardian signer needs an authority that is relied upon (§3.2) and whose scope includes `consent` on the
signed date (extends AC-CON-02). EDHR-003: whether clinical writes for a minor need a recorded authority is a dentist +
legal question (OD-GRD-05); the proposal does not add that rule. **EDHR-003 stays blocked until the whole of 002C-V
(V-1, V-2, G-1 and G-2) is approved and complete** (DEC-033). Starting 003 earlier, or with a narrower guardian
prerequisite, needs an explicit owner-approved scope decision (OD-SCOPE-01) with dentist and legal input; none is
proposed as approved here.

## 4. Architecture and persistence

### 4.1 Module boundaries

Both concepts belong to **Patients** (identity is its aggregate root; authority is a separate aggregate keyed by the
dependent and serialized on the dependent's row). New `Patients.Contracts` readers for later slices:
`IPatientIdentityGate.EnsureVerifiedAsync(patientId, tx)` (share lock, for 003) and
`IGuardianAuthorityReader.GetReliableAsync(dependentId, scope, date, tx)` (for 005B). Booking and IdentityAccess gain
no new dependency; IdentityAccess only gets the two permission constants and the role map change the owner approves.

### 4.2 Schema (planned migration M4b `PatientIdentityVerification`, additive; not part of the documentation PR)

| Object | Definition |
|---|---|
| `patients.sex` | `text NULL`, CHECK `sex IN ('male', 'female')`; no default; `NULL` = not recorded |
| `patients.current_verification_id` | `uuid NULL`; composite FK `(current_verification_id, id)` → `patient_identity_verifications (id, patient_id)`, so the referenced event always belongs to the same patient; CHECK `(identity_status = 'verified') = (current_verification_id IS NOT NULL)` |
| `ck_patients_identity_status` | Widened to include `verified`; plus CHECK `identity_status <> 'verified' OR (date_of_birth IS NOT NULL AND dob_precision = 'exact' AND sex IS NOT NULL)` |
| `patient_identity_verifications` | `id`, `patient_id`, `patient_version`, `action` (`verified`, `corrected`, `revoked`, `rejected`), `method` (CHECK `= 'in_person_patient_confirmation'` for `verified`/`corrected`, `NULL` otherwise), `in_person_confirmed`, `note`, confirmed `full_name`/`date_of_birth`/`dob_precision`/`sex`, `reason_code`, `reason`, `actor_staff_id`, `idempotency_key`, `request_fingerprint` (32 bytes), `created_at_utc`. **No document column.** Unique `(id, patient_id)` (FK target); unique `(patient_id, patient_version)` (one event per record version); unique `(actor_staff_id, idempotency_key)`. Append-only (UPDATE, DELETE, TRUNCATE refused). CHECKs: confirmed values present exactly for `verified`/`corrected`, with `dob_precision = 'exact'` and `sex` set; `in_person_confirmed` true for those; reason required for `corrected`/`revoked`/`rejected`; rejection reason codes from §2.1. Insert refused while the `patient_confirmation_enabled` marker is absent |
| `patients_identity_guard` (BEFORE UPDATE on `patients`) | See §4.2.1. Writes the reserved `first_formal_verification` marker on first use |
| Gate markers | Two new one-way markers in the existing `identity_markers` table: `patient_confirmation_enabled` and `guardian_authority_enabled` (owner CLI, previewed, audited; refused outside synthetic databases until a later release opens them, like phone sharing). These are the only gate names. `first_formal_verification` (already reserved in the 002B schema, kept to avoid a rename) records the first in-person confirmation and is not a gate |
| `review_cases` kind CHECK | Adds `verification_mismatch` (signal `in_person_mismatch`); dedupe key per patient, existing open/resolved rules |
| `guardian_authorities` | `id`, `dependent_patient_id`, `guardian_patient_id NULL`, `guardian_name NULL`, `guardian_phone NULL` (exactly one of record or name+phone; not self), `basis`, `scopes text[]`, `effective_from`, `effective_to NULL` (≥ from), guardian identity method/document type, evidence document type/note, `created_by`, `created_at_utc`, `idempotency_key`, `request_fingerprint`. Immutable after insert. Insert refused while `guardian_authority_enabled` is absent or the dependent or linked guardian is merged (share-locked check, as `refuse_merged_record`) |
| `guardian_authority_events` | Append-only: `authority_id`, `sequence` (per authority, unique), `action`, `reason`, actor, time, idempotency key |
| `patient_revisions.action` | Adds `identity_verified`, `identity_corrected`, `identity_revoked`, `identity_rejected`, `guardian_authority_added`, `guardian_authority_changed` (revoked, superseded, disputed, resolved, reconfirmed). A staff authority command revises the dependent record; `review_required` events appended as a consequence of a merge or identity change of another record add no revision to third records (the event row is the evidence) |

Indexes: `(patient_id, created_at_utc DESC, id DESC)` on verification events; `(dependent_patient_id)` and
`(guardian_patient_id)` on authorities; `(authority_id, sequence)` on authority events.

#### 4.2.1 Verification evidence integrity

| Guarantee | Enforcement |
|---|---|
| The current event belongs to the same patient | Composite FK above (database) |
| The current event is a valid attestation | `patients_identity_guard`: when `current_verification_id` is set or changed, the referenced event has `action IN ('verified','corrected')` and `patient_version = NEW.version` |
| Attested values equal the verified fields | Same trigger, on **every** update of a `verified` row: `(full_name, date_of_birth, dob_precision, sex)` must equal the current event's attested values, so no later edit can drift from the evidence without a new attestation |
| Revoked or superseded evidence cannot become current again | Versions only increase (`tr_patients_guard`) and the current event must carry the row's new version; an older event (any `patient_version < NEW.version`) can therefore never be referenced again. Leaving `verified` requires a `revoked` event with `patient_version = NEW.version` and sets `current_verification_id` to `NULL` in the same update |
| A confirmed correction appends new evidence atomically | Changing any of the four fields of a `verified` row is accepted only together with a new `corrected` event of the new version as the current event, in the same statement's transaction; otherwise the trigger refuses |
| Idempotent retries do not duplicate evidence | Unique `(actor_staff_id, idempotency_key)` plus `request_fingerprint`: a replay with the same body returns the stored result; a different body under the same key answers `409 patients.idempotency_conflict`. Two different keys racing are serialized by the row lock and `expectedVersion` (one wins), and `(patient_id, patient_version)` uniqueness makes a second event for the same version impossible |
| Status leaves `verified` only through evidence | `verified → unverified` needs the `revoked` event of the new version; `verified → quarantined` needs the same, appended by the quarantine command |
| Nothing reaches `verified` with the gate off | Event insert and the status change both check `patient_confirmation_enabled` |

**Migration and rollback.** No backfill and no status change: every existing record keeps its current
`identity_status` (`unverified`, `provisional` or `quarantined`), version, record number, DOB and precision; none
becomes `verified`, and `sex` and `current_verification_id` start `NULL` (sex is never inferred). 002B name
corrections and in-person name confirmations are **not** treated as patient confirmation. `Down` refuses once any
confirmation event, authority row or gate marker exists. The first confirmation writes `first_formal_verification`,
which permanently closes application rollback (OD-ID-08; the runbook already lists it as
`no_irreversible_identity_write`). Before the V-1 merge: backup of a populated synthetic database, restore into a
separate database, migrate the restored copy and compare the AC-VMIG-01 counts and checksums.

### 4.3 API (proposed; all POST bodies; `Idempotency-Key`; stable `status + code`)

| Route | Permission | Body / result | Errors |
|---|---|---|---|
| `POST /api/admin/patients/{id}/identity-verification` | `patients.identity.attest` | `expectedVersion`, `method` (`in_person_patient_confirmation`), `inPersonConfirmed` (`true`), `note?`, confirmed `fullName`, `dateOfBirth`, `dobPrecision`, `sex` → `{ version, identityStatus }`. Unknown fields such as a document number are refused, not ignored | `400 patients.invalid_request`, `409 patients.version_mismatch`, `409 patients.identity_values_changed` (confirmed values differ from the record), `422 patients.identity_fields_incomplete` (lists which of DOB, exact precision, sex is missing on the record), `409 patients.identity_already_verified`, `409 patients.record_merged/_archived/_quarantined`, `409 patients.verification_disabled`, `409 patients.idempotency_conflict` |
| `POST …/identity-verification/correction` | same | corrected values + `reason` + method + `inPersonConfirmed` | as above, `422 patients.reason_required`, `409 patients.identity_not_verified` |
| `POST …/identity-verification/revocation` | same | `expectedVersion`, `reason` | `409 patients.identity_not_verified` |
| `POST …/identity-verification/rejection` | same | `expectedVersion`, `reasonCode`, `note?` → also returns the review case id | `409 patients.identity_already_verified` (use revocation), the record-state errors above |
| `GET …/identity-verifications?limit=&cursor=` | `patients.write` | One page of the history, newest first, ordered by `(created_at_utc DESC, id DESC)`; `limit` 1–50 (default 20); opaque `nextCursor` encoding only the last `(created_at_utc, id)`, no personal data; no total. Every event stays readable through paging; nothing caps how many events a record may have | `400 patients.invalid_cursor` (malformed or for another record) |
| `POST /api/admin/patients/{id}/guardian-authorities` | `patients.guardianship.manage` | fields of §3.2 + `expectedVersion` | `409 patients.guardian_authority_disabled`, `409 patients.guardian_authority_conflict` (identical active authority), `422 patients.guardian_basis_not_approved` |
| `POST …/guardian-authorities/{aid}/revocation` · `/dispute` · `/dispute-resolution` | same | `expectedVersion`, `reason` | `409 patients.version_mismatch` |
| `POST …/guardian-authorities/{aid}/reconfirmation` | same | `expectedVersion`, `reason` (contents per OD-LEG-02e) | `409 patients.record_merged`, `409 patients.guardian_authority_not_suspended` |
| `GET …/guardian-authorities?limit=&cursor=` | `patients.read` (summary) / `patients.write` (evidence and events) | Same keyset paging as the verification history, ordered `(created_at_utc DESC, id DESC)`; events of one authority paged by `sequence` | `400 patients.invalid_cursor` |

Profile `GET` adds `identityStatus`, `sex` and a guardian-authority summary (count, any dispute) for holders of
`patients.read`. Nothing is added to public endpoints.

### 4.4 Transactions, concurrency and audit

The order follows the existing M4 invariants, verified in source: `tr_patients_directory_guard` refuses a
demographic or status change unless `version` increases **and** the revision of the new version already exists, and
`ReviseAsync` therefore inserts the revision first and then updates the row (`Touch` increments the version). One
transaction per command (the existing `RunAsync` wrapper, deadlock retry included):

1. Revalidate the staff account and session in the transaction (account share-locked, DEC-030); check the permission.
2. Idempotency: look up `(actor, key)`; same fingerprint → return the stored result; different → `409`.
3. Locks: authority commands take the `patients.merge` advisory lock in shared mode; then the patient row (and, for
   authorities, the linked guardian row) `FOR UPDATE` in ascending id order; check `expectedVersion`, record status
   and identity status. Let *v* be the locked version. A rejection then takes the review-case key lock and row-locks the
   open `verification_mismatch` case (if any), so its evidence row (step 4) names the case it opens or re-occurs on
   (`review_case_id`, deferred foreign key; the case row is still written at step 7). A replay returns that case.
4. Insert the evidence row with `patient_version = v + 1` (verification event, or authority + its first event).
5. Insert the `patient_revisions` row of version *v + 1* (snapshot now including `sex` and `identityStatus`).
6. Update the patient row to version *v + 1* (status, `sex`, `current_verification_id`). The BEFORE UPDATE triggers
   check the revision (step 5) and the evidence (step 4) of that same version.
7. Insert or update any required review case (`verification_mismatch` on rejection) and append any consequential
   `review_required` authority events (§3.4, G-1 only).
8. Insert the access audit row (fail closed, `503 audit.unavailable`).
9. Commit. Any failure rolls back evidence, revision, version change, review case and audit together.

Revocation, rejection, confirmed correction and quarantine of a `verified` record follow the same steps (a rejection
changes no status but still appends its event and a revision, so the history and the version stay in step). Merge already takes the exclusive advisory lock and
rows in ascending id order; verification commands lock one row, authority commands at most two in ascending order
after the shared advisory lock, so no new lock cycle is introduced. Concurrent attest + attest: one commits, the other
gets `409 patients.version_mismatch`; attest vs merge, revoke vs correction, two authority changes on one dependent:
same. Access audit kinds: `identity_attest`, `identity_correct`, `identity_revoke`, `identity_reject`,
`guardian_authority_change`, and `read` for evidence reads — no names, values, notes or reasons.

### 4.5 Angular

- **Profile → "تأكيد بيانات المريض" panel:** status badge with the §2.0 labels (لم يتم تأكيد بيانات المريض / ملف مؤقت /
  تم تأكيد بيانات المريض / ملف معزول للمراجعة), last confirmation (date, staff), actions for `doctor` and `clinic_admin`
  only: "تأكيد بيانات المريض", "تصحيح بيانات مؤكَّدة", "إلغاء التأكيد", "تسجيل عدم تطابق". Never the words "توثيق الهوية"
  or anything suggesting a document check.
- **Registration and demographics edit:** gain the optional sex selector (ذكر / أنثى, nothing pre-selected) in V-2.
- **Confirm dialog:** read-only stored name / DOB (with precision) / sex; a missing sex or DOB, or an estimated DOB,
  shows a link to the demographics edit and blocks submission; the question "هل ذكر المريض الاسم وتاريخ الميلاد والجنس
  وهي مطابقة؟"; explicit "المريض حاضر" checkbox; note with the "لا تُدخل أرقام وثائق الهوية" warning; no document
  fields; submit disabled until complete; a stale version shows a reload prompt.
- **Guardian authority panel** separate from "صلات العائلة" with the caption "سلطة قانونية — منفصلة عن صلة القرابة",
  add/revoke/dispute dialogs, active/expired/disputed states not by colour alone.
- **Gate off:** panels show "تأكيد بيانات المريض غير مفعّل" and no action.
- RTL with `bdi dir="ltr"` for dates, phones and record numbers; labelled controls; keyboard-only completion; error
  summary focused on submit; screen-reader status announcements; no PII in URLs, `localStorage` or `sessionStorage`;
  state cleared on logout; 320 px without horizontal overflow.

### 4.6 Security and privacy

Least privilege through the two new permissions; owner none; receptionist none for confirmation. No identity
document data of any kind (owner preference; OD-VER-04 counsel check pending, non-blocking). Confirmed values, notes and
reasons never reach logs, problem details or the access audit. Evidence readable only with `patients.write`. The
confirmation gate and the authority gate are one-way, owner-run and audited, separate from the code release.

## 5. Acceptance criteria (technical acceptance only)

Technical acceptance does **not** imply legal, clinical or production approval; those are recorded separately (§7).
AC-VER-* and AC-VMIG-01 are the V-1 criteria (backend); AC-VE2E-01 is V-2; AC-GRD-* are G-1/G-2 and stay proposals.
All V-1 tests run on synthetic databases with the confirmation gate marker written inside the test database only.

| Id | Criterion | Level |
|---|---|---|
| AC-VER-01 | Confirmation without documents: with the gate on, a `doctor` and a `clinic_admin` each confirm an `unverified` and a `provisional` record whose stored name, exact DOB and sex are complete: one `verified` event with method `in_person_patient_confirmation` and the confirmed values, status `verified`, revision `identity_verified`, `first_formal_verification` marker, one content-free access audit row. The request has no document field, and no table holds document data | A, I |
| AC-VER-02 | Gate off (default): every command → `409 patients.verification_disabled`; a direct SQL event insert or update to `verified` is refused by the database; nothing changes | A, I |
| AC-VER-03 | Authorization: `receptionist` (holder of `patients.identity.verify` and `patients.write`), `owner` and an account without patient permissions call confirm, correction, revocation and rejection directly with a valid session and valid CSRF token → `403`, no row changes. On a `verified` record a receptionist's 002B name correction or quarantine → `403 patients.identity_attest_required`; on an unconfirmed record both still work as in 002B. History read needs `patients.write` | A |
| AC-VER-04 | Required demographics: a record without sex, without DOB, or with an `estimated` DOB → `422 patients.identity_fields_incomplete` naming the missing items; `inPersonConfirmed` false, an unknown method, or any extra field such as a document type or number → `400`; nothing written | A |
| AC-VER-05 | Sex and DOB rules before confirmation: registration and the demographics edit accept sex `NULL`, `male`, `female` and refuse any other value (`unspecified`, empty, other case) in the API and the database; no default is applied and no value is derived from the name; an unknown DOB and an `estimated` DOB are accepted; a DOB after the clinic-local date is refused at registration, edit and correction, including around midnight when the UTC and clinic dates differ; an age is never negative; an `estimated` DOB becomes `exact` only through an explicit demographics edit with its revision, never through confirmation | A, I, U |
| AC-VER-06 | Values and versions: confirmed values that differ from the stored record → `409 patients.identity_values_changed`; a stale `expectedVersion` → `409 patients.version_mismatch`; nothing written | A |
| AC-VER-07 | Concurrency: 20 concurrent confirmations of one record → exactly one event; confirmation racing a demographics edit (including a sex or DOB change), a name correction, merge, quarantine and archive: one commits, the others conflict, no 5xx, and no `verified` record ever differs from its current event | C |
| AC-VER-08 | Confirmed correction: on a `verified` record the demographics edit of name, DOB, precision or sex → `409 patients.identity_field_locked`; DOB and sex cannot be cleared and precision cannot become `estimated`; a correction needs `patients.identity.attest` and a reason (AC-PAT-03, AC-PAT-10) and appends a `corrected` event; earlier events stay byte-identical | A, I |
| AC-VER-09 | Revocation and quarantine: revocation needs a reason, sets `unverified` (also for a record that was `provisional`), clears the current event and keeps every event; quarantine of a `verified` record by a doctor or clinic_admin appends the revocation atomically (a failure injected after the event insert leaves neither); a quarantined record cannot be confirmed and quarantine cannot be lifted (OD-VER-07) | A, I |
| AC-VER-10 | Identity mismatch: a rejection needs a reason code (and a note for `other`), appends a `rejected` event and a revision, and opens one `verification_mismatch` review case in the same transaction; a repeat increments its `occurrences`; the status does not change; a failure injected after the event leaves neither event nor case | A, I |
| AC-VER-11 | Archive, merge and reversal: archived, merged and quarantined records refused per §2.5; revocation on an archived record works; archive and reactivation keep the status and every event; a merge changes neither side's status and moves no event; the target never reads as confirmed through a `verified` source; reversal restores the source unchanged; two `verified` records with differing name, DOB, precision or sex → `409 patients.merge_identity_conflict` (default until OD-VER-05) | A, I, C |
| AC-VER-12 | No implicit confirmation: registration, staff booking, public booking, OTP send and verify, management verification, check-in, subject assignment, relationship add and end, 002B name correction, review-case resolution, merge, reversal, archive and reactivation each leave `identity_status` and the event count unchanged. (QR does not exist; its backlog issue carries the same rule) | A, I |
| AC-VER-13 | No collateral change: confirmation, correction, revocation and rejection change no contact, channel grant, proof, receipt, appointment, appointment subject, booking reference, patient id or record number (row counts and checksums before and after); public response shapes byte-identical | I, A |
| AC-VER-14 | Evidence integrity, direct SQL is refused when it: points `current_verification_id` at another patient's event, at a `revoked`/`rejected` event or at an older confirmation; changes a confirmed field without a new `corrected` event of the new version; sets `verified` without an event, with the gate off, without exact DOB or sex; inserts a second event for one `(patient_id, patient_version)`; updates or deletes any event | I |
| AC-VER-15 | Idempotency: a replay returns the same result and no second row; the same key with a different body → `409 patients.idempotency_conflict`; two different keys racing → one event | A, C |
| AC-VER-16 | History: a record with more than 50 events pages newest first by `(created_at_utc, id)`, ties broken by id, with no gap or duplicate while new events are appended concurrently; `limit` > 50 or a foreign cursor → `400`; no event is hidden and no total cap exists | A, I |
| AC-GRD-01 | With the authority gate on, an authority with approved basis, scope and evidence is created; relationship rows unchanged; no grant/contact/permission created | A, I |
| AC-GRD-02 | Gate off or unapproved basis → refused by API and database; self-authority, guardian-and-name both or neither, `to < from`, merged dependent refused | A, I |
| AC-GRD-03 | Revocation and dispute require reason, append events, keep the original; a dispute marks every authority of the dependent unreliable until resolved; expiry by date without row rewrite | A, I |
| AC-GRD-04 | Unauthorized roles `403`; `owner` none; adding a `guardian` relationship never creates an authority (AC-PAT-04) | A |
| AC-GRD-05 | Concurrent create/revoke on one dependent serialize; idempotent replay returns the same authority | C |
| AC-GRD-06 | Until OD-GRD-M1: merging when either side's cluster has an unrevoked authority (as dependent or linked guardian) → `409 patients.merge_guardian_authority_present`, nothing changes. Only if OD-GRD-M1 is approved as "allowed" (criterion then replaces the refusal): no authority or event row moves; source authorities and authorities naming a merged guardian are not relied upon; `review_required` appended to every affected authority of both clusters; the target profile lists each member's authorities by owning record | A, I |
| AC-GRD-07 | Reversal moves no row, appends `review_required` to every authority involving the reversed merge's records, and nothing is relied upon again until `reconfirmed` | A, I |
| AC-GRD-08 | A dispute on any cluster member suspends reliance for every dependent in the cluster; raising it on a merged member works; resolving it there → `409 patients.record_merged`; revoking an authority of a merged record works; creating or reconfirming one → `409 patients.record_merged` | A, I |
| AC-GRD-09 | Revocation, confirmed correction or quarantine of a linked guardian's or dependent's identity appends `review_required` in the same transaction (rollback test: failure leaves neither) | I |
| AC-GRD-10 | Deterministic races: merge × authority create, merge × reconfirm, reversal × dispute, guardian identity revoke × authority create: each ends either before or after the merge, never partly; no deadlock surfaced as 5xx; no authority relied upon across a canonical pointer | C |
| AC-GRD-11 | Authority list and events page deterministically (same rules as AC-VER-13) | A |
| AC-VMIG-01 | Migration on a populated synthetic database containing `unverified`, `provisional` and `quarantined` records (with DOBs of both precisions and none): counts, ids, record numbers, versions, identity statuses, DOBs, appointments, proofs, receipts, grants, subjects unchanged; `sex` `NULL` everywhere; no record `verified`; `Down` allowed when empty and refused after any event, authority or gate marker; rollback check reports `no_irreversible_identity_write` after the first confirmation. Rehearsal: backup, restore into a separate database, migrate the restored copy, compare counts and checksums, evidence in the PR | I, M |
| AC-VREG-01 | Full existing backend and web suites pass unchanged, including booking (R1–R20), identity (AC-IDN-06/07/REV) and the patient directory suites (`DirectoryApiTests`, `DirectoryMergeTests`, `DirectoryConcurrencyTests`, `DirectoryRemediationTests`, `DirectoryMigrationTests`) | I, A, W |
| AC-VE2E-01 | (V-2) Browser journeys per role: doctor and clinic_admin confirm, correct, revoke and record a mismatch; receptionist sees the status label but no action, and direct URLs and APIs answer 403; owner sees no panel and gets 403; gate-off state; incomplete-details state; Arabic labels of §2.0; no PII in URLs or storage | E |

## 6. Test strategy

| Area | Tests (real PostgreSQL unless U or W) |
|---|---|
| Domain rules | Unit tests for the transition table, field locks, required fields, sex values, clinic-local DOB and age (U) |
| Database invariants | `IdentityVerificationMigrationTests`: CHECKs, triggers, gate markers, append-only, review-case kind, `Down` refusal, direct-SQL bypass attempts |
| API | `IdentityVerificationApiTests`: every error code, extra-field refusal, idempotency replay, content-free and fail-closed audit, mismatch review case |
| Authorization | `StaffAuthorizationTests` route × permission table extended; role × route matrix with valid CSRF for receptionist and owner; 002B name correction and quarantine on `verified` records |
| Concurrency | Deterministic barrier tests: confirm × confirm, confirm × demographics edit, confirm × name correction, confirm × merge, confirm × quarantine, confirm × archive, correction × revoke |
| Evidence integrity | `IdentityEvidenceIntegrityTests`: the direct-SQL refusals of AC-VER-14, replay and fingerprint cases, history paging with concurrent inserts |
| No implicit confirmation | `IdentityNoImplicitConfirmationTests`: each flow of AC-VER-12 asserts unchanged status and event count |
| Booking and directory regression | Existing Booking, Identity and Directory suites unchanged; checksum assertion that no booking or grant table changes during confirmation (AC-VER-13) |
| Migration | Populated synthetic rehearsal plus backup/restore drill (AC-VMIG-01), evidence in the PR |
| Web (V-2) | Panel visibility per permission, dialogs, incomplete-details state, stale-version handling, gate-off text, RTL (W) |
| Browser (V-2) | Out-of-repo CDP journeys as in PR #48 until repository tooling exists (E) |
| Guardian (G-1/G-2) | `GuardianAuthorityApiTests`, `GuardianAuthorityMergeTests` and the guardian races of AC-GRD-05/10, when G-1 is approved |

## 7. Approvals that are not technical acceptance

Six separate kinds of approval. One never stands in for another; the owner's business preferences are **not** dentist
or legal approvals.

| # | Kind | Items | State (2026-12-13) | Needed for |
|---|---|---|---|---|
| 1 | Owner-approved technical decisions | OD-VER-T1…T6 (T7 paging kept as an owner-required safeguard) | **Approved** (DEC-034) | V-1 |
| 2 | Owner-approved operational decisions and business preferences | Decisions OD-VER-01, 02, 06, 07 (**approved**). Preferences OD-PAT-02a (sex), OD-PAT-02b (in-person confirmation without documents), OD-VER-03 (exact DOB) (**owner position recorded**) | See §8.0 | V-1 |
| 3 | Dentist approval | OD-PAT-02a, OD-PAT-02b (clinical adequacy), OD-VER-03 for V-1; OD-VER-05, OD-VER-08, OD-GRD-05 later | **Pending** | V-1 (first three); 003 |
| 4 | Qualified legal/privacy approval | OD-PAT-02a, OD-PAT-02b, OD-VER-03 for V-1; OD-VER-04 (non-blocking); OD-LEG-02a…e for G-1; OD-LEG-01 before real data | **Pending** | V-1 (first three); G-1; go-live |
| 5 | Synthetic activation authorization | Writing `patient_confirmation_enabled` with the owner CLI on a named synthetic database outside automated tests (OD-VER-02) | **Not given**; requires its own explicit authorization after V-1 and V-2 merge and staff training | Use on a shared synthetic database |
| 6 | Production authorization | A later release opens the gate for a production database, migrates it and allows real data | **Not given** | Production |

### 7.1 Three distinct levels

| Level | What it is | Who authorizes | What it does **not** imply |
|---|---|---|---|
| 1. Synthetic technical testing | Automated tests and local journeys create disposable synthetic databases (`dc_test_…` / `dc_synthetic_…`), write the gate markers inside them and exercise the full behaviour. Merging an implementation PR is technical acceptance of the code | Owner approval of the slice's decisions (§8) and the owner's merge of its Draft PR | That any gate may be switched on in a shared or persistent environment; any legal, clinical or production approval |
| 2. Gate activation | The owner runs the one-way CLI (`patient_confirmation_enabled`, `guardian_authority_enabled`) on a named database: previewed, confirmed, audited, irreversible. In the 002C-V release the CLI refuses any database outside the synthetic naming, as the phone-sharing activation does | Separate explicit owner authorization (OD-VER-02), recorded after the decision rows it depends on and staff training | Production use or real patient data |
| 3. Production authorization | A later release opens the gates for a production database, migrates it and allows real data | Owner + dentist + counsel, go-live prerequisites ([SECURITY §10](SECURITY_AND_PRIVACY.md#10-go-live-prerequisites-all-must-be-evidenced)) | — |

## 8. Decision register

Deciders: **A** architect (technical recommendation, still needs owner approval as part of the design), **O** clinic
owner, **D** dentist, **L** qualified legal/privacy counsel. §8.0 gives the current status; the tables §8.1–8.5 keep
the analysis. A row not listed as approved in §8.0 is a recommendation only.

### 8.0 Status of decisions (2026-12-13)

**Current implementation update (2026-12-28):** V-1 and its review follow-up are merged (#53/#54); the owner has
authorized V-2 implementation (DEC-035). The following dated approval history does not change the current merge state.

Recorded from the owner's instruction on Issue #49 (DEC-034). No documented dentist or legal approval exists: on 2026-12-14 the owner stated "both given", without name, date or written record (unresolved attribution, see DEC-034). V-1 is implemented as Draft PR #53, gate off, not approved.

| Id | Decision or position | Status | Recorded as |
|---|---|---|---|
| OD-VER-T1 | Independent permission `patients.identity.attest`; `patients.identity.verify` not widened | **Approved (owner)** | Technical |
| OD-VER-T2 | Append-only event table + status projection | **Approved (owner)** | Technical |
| OD-VER-T3 | One-way activation gate (`patient_confirmation_enabled`), off by default | **Approved (owner)** | Technical |
| OD-VER-T4 | Demographic editing separate from confirmation (confirmed values must equal the record) | **Approved (owner)** | Technical |
| OD-VER-T5 | Refuse confirmation of archived, merged and quarantined records | **Approved (owner)** | Technical |
| OD-VER-T6 | Database-enforced evidence integrity (§4.2.1) | **Approved (owner)** | Technical |
| OD-VER-T7 | Keyset history paging ≤ 50, newest first, no total cap | Kept as an owner-required safeguard (owner instruction §5) | Technical |
| OD-VER-01 | Only `doctor` and `clinic_admin` confirm, correct confirmed fields, reject and revoke; `receptionist` and `owner` alone never | **Approved (owner)**; differs from the earlier recommendation (a) | Operational |
| OD-VER-02 | Activation needs its own explicit authorization | **Approved (owner)** as a rule; **no** activation is authorized | Operational |
| OD-VER-06 | An identity mismatch found at confirmation opens a review case | **Approved (owner)** | Operational |
| OD-VER-07 | Quarantine cannot be lifted in this milestone | **Approved (owner)** | Operational |
| OD-PAT-02a | Sex `male`/`female`, `NULL` = not recorded; optional at registration, required to confirm; no default, no inference, no `unspecified`; never used for access | **Owner preference recorded**; dentist + counsel approval **pending** | Business preference |
| OD-PAT-02b | Routine in-person patient confirmation (§2.2), method `in_person_patient_confirmation`; no identity documents routinely required or collected; lookup mechanisms never confirm | **Owner preference recorded**; dentist + counsel approval **pending** | Business preference |
| OD-VER-03 | Exact DOB required to confirm; unknown or estimated allowed before; never invented or silently converted; future dates refused by clinic-local date; age never negative | **Owner preference recorded**; dentist + counsel approval **pending** | Business preference |
| OD-VER-04 | No identity document numbers, photographs or uploads | Follows from the OD-PAT-02b preference; counsel to confirm no legal exception (non-blocking, default "none") | Business preference |
| OD-VER-05 | Merge of conflicting confirmed records | **Pending** (D, O); fail-closed refusal stays | — |
| OD-VER-08, OD-GRD-*, OD-LEG-02*, OD-SCOPE-01 | Clinical-write meaning; guardian authority; EDHR-003 scope | **Pending**; outside V-1 | — |

### 8.1 Technical (architect recommends; owner approves the design)

| Id | Question | Why needed | Options | Recommended | Trade-offs | Decider | Blocks impl.? | Safe until approved | AC |
|---|---|---|---|---|---|---|---|---|---|
| OD-VER-T1 | New permission or widen `patients.identity.verify`? | Avoid implicit access expansion | (a) new `patients.identity.attest` (b) reuse | (a) | (a) one more permission; (b) silently gives verification to all 002B holders | A → O | Yes (V-1) | No verification | AC-VER-03 |
| OD-VER-T2 | How is verification stored? | Immutable evidence, DB enforcement | (a) event table + status projection with pairing trigger (b) columns on `patients` | (a) | (a) more tables; (b) loses history | A → O | Yes (V-1) | — | AC-VER-01/08 |
| OD-VER-T3 | Separate enable gate? | Shipping code ≠ turning it on | (a) one-way owner-run marker (b) config flag (c) none | (a) | (a) one more ops step; (b) reversible, not DB-enforced | A → O | Yes (V-1) | Gate off | AC-VER-02 |
| OD-VER-T4 | Correct and verify in one call? | Clear responsibility | (a) values must equal the record (b) allow edit in call | (a) | (a) two steps for staff | A → O | No | — | AC-VER-06 |
| OD-VER-T5 | Verification on archived/merged/quarantined | Consistency with 002B/002C | per §2.5 | §2.5 | Staff reactivate first | A → O | No | Refused | AC-VER-11 |
| OD-GRD-T1 | Guardian must be a patient record? | Avoid records for non-patients | (a) record or name+phone (b) record only | (a) | (a) weaker identity link for non-patient guardians | A → O | Yes (G-1) | No authority | AC-GRD-02 |
| OD-GRD-T2 | Authority effects | No implicit access | No grant, contact, permission or portal | as stated | Guardians' phones need the 002B grant step | A → O | No | — | AC-GRD-01/04 |
| OD-GRD-T3 | How merge, reversal and identity changes affect authority | No transfer through canonical pointers | (a) computed reliance + `review_required` suspension + shared merge lock (§3.4) (b) copy authorities to the target (c) ignore merges | (a) | (a) staff must reconfirm after merges; (b) transfers legal authority implicitly; (c) relies on authority for the wrong person | A → O | Yes (G-1) | Authority disabled | AC-GRD-06…10 |
| OD-VER-T6 | Evidence integrity enforcement | Evidence cannot drift or be reused | composite FK + version-bound current event + field equality trigger + idempotency fingerprint (§4.2.1) | as stated | More trigger logic to test | A → O | Yes (V-1) | — | AC-VER-14/15 |
| OD-VER-T7 | History size | Evidence must never be capped | keyset paging ≤ 50, newest first, no total | as stated | — | A → O | No | — | AC-VER-16, AC-GRD-11 |

### 8.2 Clinic-owner decisions

| Id | Question | Why needed | Options | Recommended | Trade-offs | Decider | Blocks impl.? | Safe until approved | AC |
|---|---|---|---|---|---|---|---|---|---|
| OD-VER-01 | Which roles attest, correct, revoke and reject? | Least privilege | (a) receptionist + doctor + clinic_admin (b) doctor + clinic_admin (c) doctor only | **Owner chose (b)** (2026-12-13) | (b) fewer people can mark a record confirmed; the front desk asks a doctor or clinic_admin | O | Decided | Nobody | AC-VER-03, AC-VE2E-01 |
| OD-GRD-01 | Which roles manage guardian authority? | Least privilege | same options | (b) doctor + clinic_admin | (a) faster intake; (b) fewer people handle legal documents | O | Yes (G-1) | Nobody | AC-GRD-04 |
| OD-VER-02 | When is the confirmation gate turned on (synthetic, later real)? | Separate from release | owner CLI after approvals and staff training | After §7 rows are recorded | — | O | No (use only) | Off | AC-VER-02 |
| OD-VER-06 | Should a rejection open a `verification_mismatch` review case? | Surface identity doubts | yes / no | Yes | More queue work | O | Decided: yes | — | AC-VER-10 |
| OD-GRD-M1 | May a record be merged while it, its cluster, or a guardian record it names has unrevoked authorities? | Merges must not move legal authority | (a) allowed, preview lists authorities, all affected suspended until reconfirmed (b) refused until staff revoke them | (a) once OD-LEG-02e defines reconfirmation | (a) keeps deduplication possible; (b) simpler but forces revocation of valid authority | O, L | Yes (G-1, merge rule) | (b) refused | AC-GRD-06 |
| OD-SCOPE-01 | May EDHR-003 start before the whole of 002C-V (e.g. after V-1/V-2 only)? | DEC-033 requires 002C-V approved and complete | (a) no: all four slices (b) yes, with a separately approved scope excluding minors | (a) unless the owner approves (b) with dentist and counsel input | (b) earlier clinical work but a minors gap | O (D, L input) | Blocks 003 | 003 blocked | — |
| OD-VER-07 | May quarantine ever be lifted (then verified)? | Recovery of mixed records | stays permanent / doctor-only lift with reason | **Decided: permanent in this milestone** | Permanent means a new record for the real person | O, D | Decided | Permanent | AC-VER-09 |

### 8.3 Dentist decisions

| Id | Question | Why needed | Options | Recommended | Trade-offs | Decider | Blocks impl.? | Safe until approved | AC |
|---|---|---|---|---|---|---|---|---|---|
| OD-PAT-02a | Sex values, meaning and whether required to confirm | Identification and clinical relevance | owner preference: `male`/`female`, `NULL` = not recorded, optional at registration, required to confirm, no `unspecified` | Approve the owner preference | A patient whose sex is not recorded cannot be confirmed; no third value exists | D, L | Yes (V-1) | No sex field, no confirmation | AC-VER-04/05 |
| OD-VER-03 | Must DOB be `exact` to confirm? | Patients who do not know their exact DOB | owner preference: exact only; unknown or estimated before confirmation | Approve the owner preference | A patient who cannot state an exact DOB stays unconfirmed, which matters for 003 if OD-VER-08 requires confirmation | D, L | Yes (V-1) | No confirmation | AC-VER-04/05 |
| OD-VER-05 | Merge with conflicting verified identities | Safety of clustered clinical reads in 003 | refuse / revoke target / allow with warning | Refuse while both verified with different name, DOB, precision or sex | Staff must revoke one side first | D, O | No (default refuse) | Refuse (`409 patients.merge_identity_conflict`) | AC-VER-11 |
| OD-VER-08 | Confirm "clinical write requires `verified`" for 003, where `verified` now means in-person patient confirmation (§2.7), not document-based identity | Core 003 gate | confirm / alternative | Confirm | A doctor or clinic_admin must confirm the patient before the first clinical write | D (L: whether any clinical workflow needs document-based identity, OD-LEG-01) | Blocks 003 | — | AC-IDN-05 (003) |
| OD-GRD-05 | Do clinical writes for a minor need a recorded authority? | Clinical workflow for children | yes / no / consent only (005B) | Decide with counsel; no rule until then | — | D, L | Blocks 003 for minors only if "yes" | No rule | — |

### 8.4 Legal and privacy decisions (qualified counsel; no compliance claim is made)

| Id | Question | Why needed | Options | Recommended | Trade-offs | Decider | Blocks impl.? | Safe until approved | AC |
|---|---|---|---|---|---|---|---|---|---|
| OD-PAT-02b | Is routine in-person patient confirmation (§2.2) without inspecting or recording identity documents acceptable for this private dental clinic? Any legally required exception? May an accompanying person state the details of a patient who cannot? | Confirmation method | owner preference: one method `in_person_patient_confirmation`, no documents | Approve the owner preference, listing any exception | Exceptions would need a separate, approved change | L, D | Yes (V-1) | No confirmation | AC-VER-01/04 |
| OD-VER-04 | Confirm that no identity document data needs to be stored; retention of confirmation events | Data minimization (Law 151/2020 questions, SECURITY §9) | owner preference: none | None | — | L, O | No (default none) | Not stored | AC-VER-01 |
| OD-LEG-02a | Age of majority / consent age for health data | Transition rules | counsel defines | No code default | — | L | Only the majority report | No age rule | AC-GRD-03 |
| OD-LEG-02b | Who may hold authority (bases), required evidence, guardian identity check | Authority vocabulary | counsel list | Counsel's list | — | L | Yes (G-1) | Authority disabled | AC-GRD-01/02 |
| OD-LEG-02c | Is a guardian mandatory for minors (registration, booking, treatment)? | Possible blocking rule | yes / no / per activity | Counsel decides; no blocking rule in 002C-V | — | L, O | No | Not mandatory | — |
| OD-LEG-02d | Authority scope codes, multiple guardians, disputes, adults lacking capacity | Conflict handling | per §3.3 | Dispute blocks reliance | — | L | Yes (G-1) | Authority disabled | AC-GRD-03 |
| OD-LEG-02e | What must a reconfirmation contain after a merge, reversal or identity change (fresh evidence, guardian present, document re-check)? | §3.4 suspends authority until reconfirmed | counsel defines | Fresh evidence check of the guardian's identity and basis | More staff work vs authority relied on for the wrong person | L | Yes (G-1 reconfirmation) | Stays suspended | AC-GRD-07/08 |
| OD-LEG-01 (Q2) | Lawful basis and consent for collecting sex, DOB and guardian data | Real data use | — | Engage counsel now | Lead time | L, O | Go-live only | Synthetic only | — |

### 8.5 Decisions that will block EDHR-003 (collect early; 003 is not started)

| Id | Question | Decider |
|---|---|---|
| 002C-V complete | All four slices (V-1, V-2, G-1, G-2) implemented, approved and complete (DEC-033); only OD-SCOPE-01 could narrow this | O, D, L |
| OD-SCOPE-01 | Any earlier or narrower start of 003 | O (D, L input) |
| OD-VER-08 | Clinical write requires `verified` | D |
| OD-CL-03 | Medical history categories, pregnancy relevance, review frequency | D |
| OD-CL-04 | Minimum content to finalize an encounter | D |
| OD-CL-05 | Staff use of in-progress/completed statuses | O, D |
| OD-AUTH-03 | Doctor clinical read scope with several doctors | O, D, L |
| OD-AUTH-06 | May another doctor amend a record | D, L |
| OD-SEC-08 | Idle timeout during clinical work | O |
| OD-GRD-05 | Minor clinical writes and authority | D, L |
| OD-LEG-01 | Counsel engaged before 003 reaches real use | O, L |

### 8.6 Consolidated professional questions (the only open questions that block V-1)

For the dentist (each a yes/no on the owner's stated preference):

1. **OD-PAT-02a:** record sex as `male` or `female` only, optional at registration and required before in-person
   confirmation, with no default and no other value?
2. **OD-VER-03:** require an exact date of birth before confirmation, while unknown or estimated dates stay allowed
   before it?
3. **OD-PAT-02b (clinical adequacy):** is in-person confirmation of name, exact DOB and sex by a doctor or clinic_admin,
   without identity documents, an adequate patient-identification step for this clinic?

For qualified legal/privacy counsel:

1. **OD-PAT-02b:** may the clinic confirm patients in person without inspecting or recording identity documents? Is any
   exception legally required (for example particular treatments or prescriptions)? May an accompanying person state
   the details of a patient who cannot (child, adult unable to communicate), without that implying guardian authority?
2. **OD-PAT-02a and OD-VER-03:** any objection to recording sex (`male`/`female`) and requiring an exact DOB for
   confirmation?
3. **OD-VER-04** (non-blocking): confirm that no identity document data needs to be kept.

Questions for later slices (OD-VER-05, OD-VER-08, OD-GRD-*, OD-LEG-01, OD-LEG-02a…e, OD-SCOPE-01) stay in §8.2–8.5 and
do not block V-1.

## 9. Implementation sequence (after approval only)

Each step is one Draft PR under the single tracking issue, synthetic data only, owner merges.

1. **V-1 In-person confirmation backend**: M4b confirmation part (`sex`, status CHECK, events, `patient_confirmation_enabled`
   gate marker, triggers, `verification_mismatch` review kind), confirm / correct / revoke / reject commands, history
   API, `patients.identity.attest` for doctor and clinic_admin, the §2.4 checks on 002B name correction and
   quarantine, audit, optional sex in registration and the demographics edit, tests AC-VER-01…16, AC-VMIG-01 (with the
   backup/restore rehearsal), AC-VREG-01. Owner decisions recorded (OD-VER-T1…T6, OD-VER-01/02/06/07). **Still
   needs** its professional-approval attribution retained in the project record (§8.6). **Implementation update:**
   merged in #53/#54. Not in V-1: UI, QR, guardian authority, shared-phone activation, any activation outside tests.
2. **V-2 Confirmation UI**: panel, dialogs, sex selector, merge-preview status, browser journeys AC-VE2E-01.
3. **G-1 Guardian authority backend**: tables, gate, permission, API, merge/reversal integration, AC-GRD-01…11.
   Needs OD-LEG-02b/d/e, OD-GRD-01, OD-GRD-M1, OD-GRD-T1, OD-GRD-T3.
4. **G-2 Guardian UI**: panel, dialogs, journeys.

V-1 is merged and the owner authorized V-2 implementation on 2026-12-28 (DEC-035). The professional-approval record
remains as described in §8.0; activation remains separately gated. EDHR-003 stays blocked
until **all four** slices are approved and complete (DEC-033); a narrower prerequisite needs OD-SCOPE-01, which is not
proposed as approved.
