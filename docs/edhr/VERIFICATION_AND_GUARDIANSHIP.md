# EDHR-002C-V — Formal identity verification and guardian authority (proposed design, HOLD)

**Status: proposed, not approved, not implemented.** This document is the architect's technical proposal for the
gated sub-slice split out of EDHR-002C by DEC-033. Nothing here is decided. Implementation stays on **HOLD** until the
decisions in [§8](#8-decision-register) marked "blocks" are explicitly recorded by the named decision-makers in the
tracking issue and in [OPEN_DECISIONS](OPEN_DECISIONS.md). No statement here claims compliance with Egyptian law; legal
questions are for qualified counsel.

Until approval the current behaviour stays: the database refuses `verified`, no relationship carries authority, no
DOB-based rule exists, phone sharing stays off.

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
self-serve bookings for one record. Formal verification proves, in person, that the record's name, date of birth and sex
belong to the person in front of staff. Neither implies the other, and this design changes neither OTP, proofs nor
grants.

## 2. Formal patient identity verification

### 2.1 States and transitions (proposed)

`identity_status` stays the single summary column; the authoritative evidence is an append-only event table (§4).

| From → to | Trigger | Permission | Notes |
|---|---|---|---|
| `unverified` → `verified` | Attest | `patients.identity.attest` (new) | Requires the verification gate (§4.3) and the required fields (OD-PAT-02) |
| `provisional` → `verified` | Attest | same | Closes no review case automatically; staff resolve the case separately |
| `verified` → `unverified` | Revoke (reason) | same | Evidence stays; the record must be re-verified |
| `verified` → `quarantined` | Quarantine (002B action) | `patients.identity.verify` | The same transaction appends a revocation event with reason `quarantined` |
| `quarantined` → anything | — | — | Not possible (lifting quarantine stays out of scope, OD-VER-07) |
| any → `verified` on an `archived` or `merged` record | — | — | Refused: reactivate first; a merged record answers `409 patients.record_merged` with the canonical id |

**Rejection** (evidence does not match, person not present, document unacceptable) appends a `rejected` event with a
reason code and leaves the status unchanged. Optionally it opens a review case of a new kind `verification_mismatch`
(OD-VER-06).

**Correction of a verified record.** Name, DOB, DOB precision and sex of a verified record are *locked* against the
ordinary demographic edit (`409 patients.identity_field_locked`). A change goes through a "verified correction":
`patients.identity.attest`, mandatory reason, and a new attestation of the corrected values in the same transaction
(AC-PAT-10). The 002B name correction on a verified record follows the same rule. DOB and sex can never be cleared on a
verified record (AC-PAT-03). Address, email and contacts stay ordinary edits.

### 2.2 Method and evidence (vocabulary needs legal approval, OD-PAT-02b)

| Field | Proposal | Data minimization |
|---|---|---|
| `method` | `in_person_document`, `in_person_known_to_staff`, `in_person_guardian_document` (a guardian presents the dependent's document), `other` (note required) | — |
| `document_type` | Required for the `*_document` methods: proposed placeholders `national_id_card`, `passport`, `birth_certificate`, `other`. Final list from counsel | **No document number and no scan is stored** unless counsel and owner decide otherwise (OD-VER-04). There is no attachment storage before 005A |
| `note` | Optional, ≤ 300 characters; UI warns "do not enter document numbers" | Personal data class S; never logged |
| `attested values` | Snapshot of the name, DOB, precision and sex that staff confirmed | Kept with the event (immutable evidence) |
| `in_person_confirmed` | Must be `true` (the staff member confirms they checked the original in person) | — |

### 2.3 Demographics

| Field | At registration (today) | To verify (proposal, OD-PAT-02) |
|---|---|---|
| Full name | Required | Required, confirmed as on the evidence |
| Date of birth | Optional; unknown stays unknown | Required. Precision `exact` required unless dentist + counsel allow `estimated` (OD-VER-03). No "year only" precision is added unless decided |
| Sex | Not collected | Proposed column `sex` with values `female`, `male`, `unspecified`; `NULL` = not recorded. Purpose: identification and clinical relevance as decided by the dentist; it drives **no** automatic rule, dose, alert or access decision. Whether `unspecified` may be verified is OD-PAT-02a |

**Recording sex before the first verification.** Once OD-PAT-02a is approved, `sex` becomes an optional field of
registration and of the ordinary demographics edit (`patients.write`, revision `demographics`, same version rules as
DOB). Recording it is **not** verification. The verify dialog then shows the stored name, DOB, precision and sex
read-only; if any is missing or wrong, staff fix it through the demographics edit (or the 002B name correction) first and
then verify, which is why the API refuses confirmed values that differ from the record (OD-VER-T4). The M4 directory
guard is extended so that `sex` is part of the "change needs its revision" and "merged record is frozen" column sets.
| National id, occupation | Not collected | Not collected (OD-PAT-03 legal part) |

No DOB, age or sex value drives any authorization, booking or guardian rule in this slice.

### 2.4 Authorized roles (owner decision OD-VER-01)

A **new** permission `patients.identity.attest` (attest, verified correction, revoke, reject) is proposed instead of
widening `patients.identity.verify`, whose 002B holders were approved for correction and quarantine only. Granting the
new permission to a role is an explicit owner decision; nothing is inherited. Reading the verification history needs
`patients.write` (like revisions). `owner` alone never holds it.

### 2.5 Records in special states

| Record | Verify | Revoke | Notes |
|---|---|---|---|
| `active` + `unverified`/`provisional` | yes | — | |
| `active` + `verified` | `409 patients.identity_already_verified` | yes | Verified correction instead of re-attest |
| `archived` | `409 patients.record_archived` | yes | Revocation must stay possible to remove trust |
| `merged` (source) | `409 patients.record_merged` | `409 patients.record_merged` | Its events stay visible on its own history |
| `quarantined` | `409 patients.record_quarantined` | — | Already not verified |

**Merge.** Verification never transfers through a merge: the target keeps its own status; a verified source stays
`verified` but frozen while merged. The merge preview shows each side's status and flags differing verified DOB or sex.
Whether a merge involving conflicting verified identities must be refused or must revoke the target's verification is
OD-VER-05: a dentist and owner decision (clinical safety of clustered reads and staff workflow); counsel is consulted
only if OD-PAT-02b makes one kind of evidence legally prevail over another. Recommendation and fail-closed default
until decided: refuse while both sides are verified with different name, DOB, precision or sex
(`409 patients.merge_identity_conflict`); staff revoke one side's verification first, with a reason. Reversal restores the
source unchanged. Merge and verification serialize on the patient row lock (merge already locks rows `FOR UPDATE` in
ascending id order under its global lock).

### 2.6 Compatibility (nothing widens)

Verification creates, changes or revokes no contact, channel grant, proof, receipt, appointment, appointment subject or
booking reference. Public responses never contain identity status. Staff booking never requires `verified`. The
appointment subject (002B) keeps its own rules. EDHR-003 will require `verified` for clinical writes through a Patients
contract read under a share lock in the clinical transaction (AC-IDN-05, 003 part).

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
| Guardian identity check | Same method / document-type vocabulary as §2.2; no numbers or scans |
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
| **Identity change of a guardian with a patient record** | In the same transaction, a revocation, verified correction or quarantine of the guardian record's identity appends `review_required` (`guardian_identity_changed`) to every unrevoked authority naming it. A name + phone guardian is immutable: a change is supersession plus a new authority with fresh evidence |
| **Identity change of the dependent** | Revocation, verified correction or quarantine of the dependent appends `review_required` (`dependent_identity_changed`) to its unrevoked authorities |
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

### 4.2 Schema (proposed migration M4b `PatientIdentityVerification`, additive)

| Object | Definition |
|---|---|
| `patients.sex` | `text NULL`, CHECK in the approved list (OD-PAT-02a) |
| `patients.current_verification_id` | `uuid NULL`; composite FK `(current_verification_id, id)` → `patient_identity_verifications (id, patient_id)`, so the referenced event always belongs to the same patient; CHECK `(identity_status = 'verified') = (current_verification_id IS NOT NULL)` |
| `ck_patients_identity_status` | Widened to include `verified`; plus CHECK `identity_status <> 'verified' OR (date_of_birth IS NOT NULL AND sex IS NOT NULL [AND dob_precision = 'exact' per OD-VER-03])` |
| `patient_identity_verifications` | `id`, `patient_id`, `patient_version`, `action` (`verified`, `corrected`, `revoked`, `rejected`), `method`, `document_type`, `note`, attested `full_name`/`date_of_birth`/`dob_precision`/`sex`, `reason_code`, `reason`, `actor_staff_id`, `idempotency_key`, `request_fingerprint` (32 bytes), `created_at_utc`. Unique `(id, patient_id)` (FK target); unique `(patient_id, patient_version)` (one event per record version); unique `(actor_staff_id, idempotency_key)`. Append-only (UPDATE, DELETE, TRUNCATE refused). CHECKs: method/document pairing; attested values present exactly for `verified`/`corrected`; reason required for `corrected`/`revoked`/`rejected`. Insert refused while the `formal_verification_enabled` marker is absent |
| `patients_identity_guard` (BEFORE UPDATE on `patients`) | See §4.2.1. Writes the reserved `first_formal_verification` marker on first use |
| Gate markers | Two new one-way markers in the existing `identity_markers` table: `formal_verification_enabled` and `guardian_authority_enabled` (owner CLI, previewed, audited; refused outside synthetic databases until a later release opens them, like phone sharing). These are the only gate names; `first_formal_verification` (already reserved) records first use and is not a gate |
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
| A verified correction appends new evidence atomically | Changing any of the four fields of a `verified` row is accepted only together with a new `corrected` event of the new version as the current event, in the same statement's transaction; otherwise the trigger refuses |
| Idempotent retries do not duplicate evidence | Unique `(actor_staff_id, idempotency_key)` plus `request_fingerprint`: a replay with the same body returns the stored result; a different body under the same key answers `409 patients.idempotency_conflict`. Two different keys racing are serialized by the row lock and `expectedVersion` (one wins), and `(patient_id, patient_version)` uniqueness makes a second event for the same version impossible |
| Status leaves `verified` only through evidence | `verified → unverified` needs the `revoked` event of the new version; `verified → quarantined` needs the same, appended by the quarantine command |
| Nothing reaches `verified` with the gate off | Event insert and the status change both check `formal_verification_enabled` |

**Migration and rollback.** No backfill and no status change: every existing record keeps its current
`identity_status` (`unverified`, `provisional` or `quarantined`) and its current version; none becomes `verified`, and
`sex` and `current_verification_id` start `NULL`. 002B name corrections are **not** treated as verification. `Down` refuses once any verification event, authority row or gate marker exists. The first attestation
writes `first_formal_verification`, which permanently closes application rollback (OD-ID-08; the runbook already
lists it as `no_irreversible_identity_write`). Rehearsal on a restored populated synthetic database before merge.

### 4.3 API (proposed; all POST bodies; `Idempotency-Key`; stable `status + code`)

| Route | Permission | Body / result | Errors |
|---|---|---|---|
| `POST /api/admin/patients/{id}/identity-verification` | `patients.identity.attest` | `expectedVersion`, `method`, `documentType?`, `note?`, `inPersonConfirmed`, confirmed `fullName`, `dateOfBirth`, `dobPrecision`, `sex` → `{ version, identityStatus }` | `400 patients.invalid_request`, `409 patients.version_mismatch`, `409 patients.identity_values_changed` (confirmed values differ from the record), `422 patients.verification_evidence_required`, `409 patients.identity_already_verified`, `409 patients.record_merged/_archived/_quarantined`, `409 patients.verification_disabled`, `409 patients.idempotency_conflict` |
| `POST …/identity-verification/correction` | same | values + `reason` + method | as above, `422 patients.reason_required` |
| `POST …/identity-verification/revocation` | same | `expectedVersion`, `reason` | `409 patients.identity_not_verified` |
| `POST …/identity-verification/rejection` | same | `expectedVersion`, `reasonCode`, `note?` | — |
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
   and identity status. Let *v* be the locked version.
4. Insert the evidence row with `patient_version = v + 1` (verification event, or authority + its first event).
5. Insert the `patient_revisions` row of version *v + 1* (snapshot now including `sex` and `identityStatus`).
6. Update the patient row to version *v + 1* (status, `sex`, `current_verification_id`). The BEFORE UPDATE triggers
   check the revision (step 5) and the evidence (step 4) of that same version.
7. Append any consequential `review_required` authority events (§3.4).
8. Insert the access audit row (fail closed, `503 audit.unavailable`).
9. Commit. Any failure rolls back evidence, revision, version change and audit together.

Revocation, rejection and quarantine follow the same steps (a rejection changes no status but still appends its event
and a revision, so the history and the version stay in step). Merge already takes the exclusive advisory lock and
rows in ascending id order; verification commands lock one row, authority commands at most two in ascending order
after the shared advisory lock, so no new lock cycle is introduced. Concurrent attest + attest: one commits, the other
gets `409 patients.version_mismatch`; attest vs merge, revoke vs correction, two authority changes on one dependent:
same. Access audit kinds: `identity_attest`, `identity_correct`, `identity_revoke`, `identity_reject`,
`guardian_authority_change`, and `read` for evidence reads — no names, values, notes or reasons.

### 4.5 Angular

- **Profile → "الهوية" panel:** status badge (غير موثّق / مؤقت / موثّق / معزول), last verification (method, date, staff),
  actions by permission: "توثيق الهوية", "تصحيح بيانات موثّقة", "إلغاء التوثيق", "تسجيل رفض".
- **Demographics edit:** gains the optional sex selector after OD-PAT-02a (Arabic labels from the approved list).
- **Verify dialog:** read-only current name / DOB / sex (a missing value shows a link to the demographics edit and
  blocks submission) with "these match the original document" confirmation, method,
  document type, note with the no-numbers warning, explicit in-person checkbox; submit disabled until complete; a stale
  version shows a reload prompt.
- **Guardian authority panel** separate from "صلات العائلة" with the caption "سلطة قانونية — منفصلة عن صلة القرابة",
  add/revoke/dispute dialogs, active/expired/disputed states not by colour alone.
- **Gate off:** panels show "التوثيق الرسمي غير مفعّل" and no action.
- RTL with `bdi dir="ltr"` for dates, phones and record numbers; labelled controls; keyboard-only completion; error
  summary focused on submit; screen-reader status announcements; no PII in URLs, `localStorage` or `sessionStorage`;
  state cleared on logout; 320 px without horizontal overflow.

### 4.6 Security and privacy

Least privilege through the two new permissions; owner none. No document numbers or scans (pending OD-VER-04). Notes and
reasons never reach logs, problem details or the access audit. Evidence readable only with `patients.write`. The
verification gate and the authority gate are one-way, owner-run and audited, separate from the code release.

## 5. Acceptance criteria (proposed; technical acceptance only)

Technical acceptance does **not** imply legal, clinical or production approval; those are recorded separately (§7).

| Id | Criterion | Level |
|---|---|---|
| AC-VER-01 | With the gate on, an authorized role verifies an `unverified` and a `provisional` record: one `verified` event, status `verified`, revision `identity_verified`, `first_formal_verification` marker, one audit row without content | A, I |
| AC-VER-02 | With the gate off: `409 patients.verification_disabled`; a direct SQL update to `verified` is refused by the database | A, I |
| AC-VER-03 | Each role without `patients.identity.attest` (including `owner` and every holder of only `patients.identity.verify`) gets `403`, with a valid CSRF token, and no row changes | A |
| AC-VER-04 | Missing DOB, missing sex, disallowed precision, missing document type for a document method, `inPersonConfirmed` false, unknown method → `422`/`400` by field; nothing written | A |
| AC-VER-05 | Confirmed values differing from the record → `409 patients.identity_values_changed`; stale version → `409 patients.version_mismatch` | A |
| AC-VER-06 | 20 concurrent attests of one record: exactly one event; attest racing merge, demographics edit, quarantine: one commits, others conflict, no 5xx | C |
| AC-VER-07 | Verified record: demographics edit of name/DOB/sex → `409 patients.identity_field_locked`; DOB/sex cannot be cleared (AC-PAT-03); verified correction requires reason (AC-PAT-10) and appends a new attestation | A, I |
| AC-VER-08 | Revoke and reject require reason; revoke returns status to `unverified`; quarantine of a verified record appends a revocation; history immutable (UPDATE/DELETE refused) | A, I |
| AC-VER-09 | Archived, merged and quarantined records refused per §2.5; merge preview shows both statuses; a merge never changes either side's status; reversal restores the source unchanged; OD-VER-05 rule enforced | A, I, C |
| AC-VER-10 | Verification changes no contact, grant, proof, receipt, appointment, subject or booking reference (row-count and checksum assertions); public responses byte-identical in shape before and after | I, A |
| AC-VER-11 | Direct SQL is refused when it: points `current_verification_id` at another patient's event, at a `revoked`/`rejected` event or at an older attestation; changes a verified field without a new `corrected` event of the new version; sets `verified` without evidence or with the gate off; inserts a second event for one `(patient_id, patient_version)` | I |
| AC-VER-12 | Idempotent replay returns the same event and no second row; same key with a different body → `409 patients.idempotency_conflict`; two keys racing → one event | A, C |
| AC-VER-13 | History of a record with more than 50 events pages newest first by `(created_at_utc, id)`, ties broken by id, with no gap or duplicate while new events are appended concurrently; `limit` > 50 or a foreign cursor → `400`; no event is ever hidden or capped | A, I |
| AC-VER-14 | A merge of two verified records with differing name, DOB, precision or sex → `409 patients.merge_identity_conflict` (default until OD-VER-05) | A, I |
| AC-GRD-01 | With the authority gate on, an authority with approved basis, scope and evidence is created; relationship rows unchanged; no grant/contact/permission created | A, I |
| AC-GRD-02 | Gate off or unapproved basis → refused by API and database; self-authority, guardian-and-name both or neither, `to < from`, merged dependent refused | A, I |
| AC-GRD-03 | Revocation and dispute require reason, append events, keep the original; a dispute marks every authority of the dependent unreliable until resolved; expiry by date without row rewrite | A, I |
| AC-GRD-04 | Unauthorized roles `403`; `owner` none; adding a `guardian` relationship never creates an authority (AC-PAT-04) | A |
| AC-GRD-05 | Concurrent create/revoke on one dependent serialize; idempotent replay returns the same authority | C |
| AC-GRD-06 | Until OD-GRD-M1: merging when either side's cluster has an unrevoked authority (as dependent or linked guardian) → `409 patients.merge_guardian_authority_present`, nothing changes. Only if OD-GRD-M1 is approved as "allowed" (criterion then replaces the refusal): no authority or event row moves; source authorities and authorities naming a merged guardian are not relied upon; `review_required` appended to every affected authority of both clusters; the target profile lists each member's authorities by owning record | A, I |
| AC-GRD-07 | Reversal moves no row, appends `review_required` to every authority involving the reversed merge's records, and nothing is relied upon again until `reconfirmed` | A, I |
| AC-GRD-08 | A dispute on any cluster member suspends reliance for every dependent in the cluster; raising it on a merged member works; resolving it there → `409 patients.record_merged`; revoking an authority of a merged record works; creating or reconfirming one → `409 patients.record_merged` | A, I |
| AC-GRD-09 | Revocation, verified correction or quarantine of a linked guardian's or dependent's identity appends `review_required` in the same transaction (rollback test: failure leaves neither) | I |
| AC-GRD-10 | Deterministic races: merge × authority create, merge × reconfirm, reversal × dispute, guardian identity revoke × authority create: each ends either before or after the merge, never partly; no deadlock surfaced as 5xx; no authority relied upon across a canonical pointer | C |
| AC-GRD-11 | Authority list and events page deterministically (same rules as AC-VER-13) | A |
| AC-VMIG-01 | Migration on a populated synthetic database containing `unverified`, `provisional` and `quarantined` records: counts, ids, record numbers, versions, identity statuses, appointments, proofs, grants, subjects unchanged; no record `verified`; `Down` allowed when empty and refused after any event, authority or gate marker; rollback check reports `no_irreversible_identity_write` after the first attestation | I |
| AC-VREG-01 | Full existing backend and web suites, R1–R20, AC-IDN-06/07/REV, DirectoryMerge/Concurrency tests pass unchanged | I, A, W |
| AC-VE2E-01 | Browser journeys per role: receptionist / doctor / clinic_admin per OD-VER-01; owner sees no panel and direct URLs and APIs answer 403; gate-off state; no PII in URLs or storage | E |

## 6. Test strategy

| Area | Tests (real PostgreSQL unless W) |
|---|---|
| Domain rules | Unit tests for transition table, field-lock rules, evidence pairing |
| Database invariants | `IdentityVerificationMigrationTests`: CHECKs, triggers, gate markers, append-only, Down refusal, direct-SQL bypass attempts |
| API | `IdentityVerificationApiTests`, `GuardianAuthorityApiTests`: every error code, idempotency replay, audit row content-free, fail-closed audit |
| Authorization | `StaffAuthorizationTests` route × permission table extended; role × route matrix; CSRF-valid 403 |
| Concurrency | Deterministic barrier tests: attest × attest, attest × merge, attest × quarantine, correction × revoke, authority create × revoke, merge × authority create, merge × reconfirm, reversal × dispute, guardian identity revoke × authority create |
| Evidence integrity | `IdentityEvidenceIntegrityTests`: the direct-SQL refusals of AC-VER-11, replay/fingerprint cases, history and authority paging with concurrent inserts |
| Merge compatibility | `GuardianAuthorityMergeTests`: AC-GRD-06…09 with multi-member clusters, both-sides authorities, merged guardian records |
| Booking regression | Existing Booking/Identity suites; added assertion that no booking table changes during verification |
| Web | Panel visibility per permission, dialogs, stale-version handling, gate-off text, RTL snapshot checks (W) |
| Browser | Out-of-repo CDP journeys as in PR #48 until repository tooling exists (E) |
| Migration | Populated synthetic rehearsal + backup/restore drill evidence in the PR |

## 7. Approvals that are not technical acceptance

| Approval | By | Needed for |
|---|---|---|
| Sex values, verification requirements, DOB precision | Dentist + counsel | Starting implementation slice V-1 |
| Methods and evidence, storage of numbers/scans | Counsel | V-1 |
| Guardian bases, scopes, evidence, majority, mandatory guardian | Counsel | G-1 |
| Roles for attest and guardianship | Owner | V-1 / G-1 |
| Turning the verification or authority gate on (even on synthetic data) | Owner, separate authorization | Use |
| Production migration and real data | Owner + counsel (go-live) | Production |

### 7.1 Three distinct levels

| Level | What it is | Who authorizes | What it does **not** imply |
|---|---|---|---|
| 1. Synthetic technical testing | Automated tests and local journeys create disposable synthetic databases (`dc_test_…` / `dc_synthetic_…`), write the gate markers inside them and exercise the full behaviour. Merging an implementation PR is technical acceptance of the code | Owner approval of the slice's decisions (§8) and the owner's merge of its Draft PR | That any gate may be switched on in a shared or persistent environment; any legal, clinical or production approval |
| 2. Gate activation | The owner runs the one-way CLI (`formal_verification_enabled`, `guardian_authority_enabled`) on a named database: previewed, confirmed, audited, irreversible. In the 002C-V release the CLI refuses any database outside the synthetic naming, as the phone-sharing activation does | Separate explicit owner authorization (OD-VER-02), recorded after the decision rows it depends on and staff training | Production use or real patient data |
| 3. Production authorization | A later release opens the gates for a production database, migrates it and allows real data | Owner + dentist + counsel, go-live prerequisites ([SECURITY §10](SECURITY_AND_PRIVACY.md#10-go-live-prerequisites-all-must-be-evidenced)) | — |

## 8. Decision register

Deciders: **A** architect (technical recommendation, still needs owner approval as part of the design), **O** clinic
owner, **D** dentist, **L** qualified legal/privacy counsel. **Every row is a recommendation; none is approved.**

### 8.1 Technical (architect recommends; owner approves the design)

| Id | Question | Why needed | Options | Recommended | Trade-offs | Decider | Blocks impl.? | Safe until approved | AC |
|---|---|---|---|---|---|---|---|---|---|
| OD-VER-T1 | New permission or widen `patients.identity.verify`? | Avoid implicit access expansion | (a) new `patients.identity.attest` (b) reuse | (a) | (a) one more permission; (b) silently gives verification to all 002B holders | A → O | Yes (V-1) | No verification | AC-VER-03 |
| OD-VER-T2 | How is verification stored? | Immutable evidence, DB enforcement | (a) event table + status projection with pairing trigger (b) columns on `patients` | (a) | (a) more tables; (b) loses history | A → O | Yes (V-1) | — | AC-VER-01/08 |
| OD-VER-T3 | Separate enable gate? | Shipping code ≠ turning it on | (a) one-way owner-run marker (b) config flag (c) none | (a) | (a) one more ops step; (b) reversible, not DB-enforced | A → O | Yes (V-1) | Gate off | AC-VER-02 |
| OD-VER-T4 | Correct and verify in one call? | Clear responsibility | (a) values must equal the record (b) allow edit in call | (a) | (a) two steps for staff | A → O | No | — | AC-VER-05 |
| OD-VER-T5 | Verification on archived/merged/quarantined | Consistency with 002B/002C | per §2.5 | §2.5 | Staff reactivate first | A → O | No | Refused | AC-VER-09 |
| OD-GRD-T1 | Guardian must be a patient record? | Avoid records for non-patients | (a) record or name+phone (b) record only | (a) | (a) weaker identity link for non-patient guardians | A → O | Yes (G-1) | No authority | AC-GRD-02 |
| OD-GRD-T2 | Authority effects | No implicit access | No grant, contact, permission or portal | as stated | Guardians' phones need the 002B grant step | A → O | No | — | AC-GRD-01/04 |
| OD-GRD-T3 | How merge, reversal and identity changes affect authority | No transfer through canonical pointers | (a) computed reliance + `review_required` suspension + shared merge lock (§3.4) (b) copy authorities to the target (c) ignore merges | (a) | (a) staff must reconfirm after merges; (b) transfers legal authority implicitly; (c) relies on authority for the wrong person | A → O | Yes (G-1) | Authority disabled | AC-GRD-06…10 |
| OD-VER-T6 | Evidence integrity enforcement | Evidence cannot drift or be reused | composite FK + version-bound current event + field equality trigger + idempotency fingerprint (§4.2.1) | as stated | More trigger logic to test | A → O | Yes (V-1) | — | AC-VER-11/12 |
| OD-VER-T7 | History size | Evidence must never be capped | keyset paging ≤ 50, newest first, no total | as stated | — | A → O | No | — | AC-VER-13, AC-GRD-11 |

### 8.2 Clinic-owner decisions

| Id | Question | Why needed | Options | Recommended | Trade-offs | Decider | Blocks impl.? | Safe until approved | AC |
|---|---|---|---|---|---|---|---|---|---|
| OD-VER-01 | Which roles attest, correct, revoke and reject? | Least privilege | (a) receptionist + doctor + clinic_admin (b) doctor + clinic_admin (c) doctor only | (a), with revoke also (a) | (a) matches check-in workflow; (c) slows the front desk | O | Yes (V-1) | Nobody | AC-VER-03, AC-VE2E-01 |
| OD-GRD-01 | Which roles manage guardian authority? | Least privilege | same options | (b) doctor + clinic_admin | (a) faster intake; (b) fewer people handle legal documents | O | Yes (G-1) | Nobody | AC-GRD-04 |
| OD-VER-02 | When is the verification gate turned on (synthetic, later real)? | Separate from release | owner CLI after approvals and staff training | After §7 rows are recorded | — | O | No (use only) | Off | AC-VER-02 |
| OD-VER-06 | Should a rejection open a `verification_mismatch` review case? | Surface identity doubts | yes / no | Yes | More queue work | O | No | Event only | AC-VER-08 |
| OD-GRD-M1 | May a record be merged while it, its cluster, or a guardian record it names has unrevoked authorities? | Merges must not move legal authority | (a) allowed, preview lists authorities, all affected suspended until reconfirmed (b) refused until staff revoke them | (a) once OD-LEG-02e defines reconfirmation | (a) keeps deduplication possible; (b) simpler but forces revocation of valid authority | O, L | Yes (G-1, merge rule) | (b) refused | AC-GRD-06 |
| OD-SCOPE-01 | May EDHR-003 start before the whole of 002C-V (e.g. after V-1/V-2 only)? | DEC-033 requires 002C-V approved and complete | (a) no: all four slices (b) yes, with a separately approved scope excluding minors | (a) unless the owner approves (b) with dentist and counsel input | (b) earlier clinical work but a minors gap | O (D, L input) | Blocks 003 | 003 blocked | — |
| OD-VER-07 | May quarantine ever be lifted (then verified)? | Recovery of mixed records | stays permanent / doctor-only lift with reason | Stays permanent in 002C-V; revisit later | Permanent means a new record for the real person | O, D | No | Permanent | AC-VER-09 |

### 8.3 Dentist decisions

| Id | Question | Why needed | Options | Recommended | Trade-offs | Decider | Blocks impl.? | Safe until approved | AC |
|---|---|---|---|---|---|---|---|---|---|
| OD-PAT-02a | Sex values, meaning and whether required to verify | Identification and clinical relevance | `female`/`male`/`unspecified`; required or optional | Those three; required (value `unspecified` allowed) | Required improves identification; `unspecified` avoids forcing a value | D, L | Yes (V-1) | No sex field, no verification | AC-VER-04 |
| OD-VER-03 | Must DOB be `exact` to verify? | Patients without documents | exact only / estimated allowed with method note | Exact only, estimated with `other` method + note if counsel agrees | Excluding undocumented patients vs weaker identity | D, L | Yes (V-1) | No verification | AC-VER-04 |
| OD-VER-05 | Merge with conflicting verified identities | Safety of clustered clinical reads in 003 | refuse / revoke target / allow with warning | Refuse while both verified with different name, DOB, precision or sex | Staff must revoke one side first | D, O (L consulted only if OD-PAT-02b ranks evidence) | No (default refuse) | Refuse (`409 patients.merge_identity_conflict`) | AC-VER-09, AC-VER-14 |
| OD-VER-08 | Confirm "clinical write requires `verified`" for 003 | Core 003 gate | confirm / alternative | Confirm | Front desk must verify before the dentist writes | D | Blocks 003 | — | AC-IDN-05 (003) |
| OD-GRD-05 | Do clinical writes for a minor need a recorded authority? | Clinical workflow for children | yes / no / consent only (005B) | Decide with counsel; no rule until then | — | D, L | Blocks 003 for minors only if "yes" | No rule | — |

### 8.4 Legal and privacy decisions (qualified counsel; no compliance claim is made)

| Id | Question | Why needed | Options | Recommended | Trade-offs | Decider | Blocks impl.? | Safe until approved | AC |
|---|---|---|---|---|---|---|---|---|---|
| OD-PAT-02b | Acceptable verification methods and documents; is "known to staff" acceptable? | Evidence vocabulary | list per §2.2 | Counsel's list | — | L | Yes (V-1) | No verification | AC-VER-04 |
| OD-VER-04 | May document numbers or scans be stored; retention of evidence? | Data minimization (Law 151/2020 questions, SECURITY §9) | none / last digits / number / scan after 005A | None | Weaker audit trail vs less sensitive data | L, O | No (default none) | Not stored | AC-VER-01 |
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

## 9. Implementation sequence (after approval only)

Each step is one Draft PR under the single tracking issue, synthetic data only, owner merges.

1. **V-1 Verification backend**: M4b verification part (sex, status CHECK, events, gate marker, triggers), commands,
   API, `patients.identity.attest`, audit, sex in registration and demographics, tests AC-VER-01…14, AC-VMIG-01,
   AC-VREG-01. Needs OD-PAT-02a/b, OD-VER-01,
   OD-VER-03, OD-VER-T1…T3, OD-VER-T6.
2. **V-2 Verification UI**: identity panel and dialogs, merge-preview status, browser journeys AC-VE2E-01.
3. **G-1 Guardian authority backend**: tables, gate, permission, API, merge/reversal integration, AC-GRD-01…11.
   Needs OD-LEG-02b/d/e, OD-GRD-01, OD-GRD-M1, OD-GRD-T1, OD-GRD-T3.
4. **G-2 Guardian UI**: panel, dialogs, journeys.

V-1/V-2 can proceed when their decisions are recorded even if the guardian decisions are not. EDHR-003 stays blocked
until **all four** slices are approved and complete (DEC-033); a narrower prerequisite needs OD-SCOPE-01, which is not
proposed as approved.
