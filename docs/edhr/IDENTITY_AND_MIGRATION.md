# Identity, booking ownership and migration

Requirements: [FR-IDN-01…08](REQUIREMENTS.md#4-identity-and-booking-ownership). Schema:
[DATABASE_DESIGN](DATABASE_DESIGN.md). Decisions: [OPEN_DECISIONS](OPEN_DECISIONS.md). Runbook:
[ROLLBACK_RUNBOOK](ROLLBACK_RUNBOOK.md).

**Status:** owner-approved for implementation in EDHR-002B (Issue #41, DEC-031). Dentist, legal, production migration
and activation gates remain **unapproved**. Sections marked "proposed, Issue #41" below are implemented as written
unless §0 says otherwise.

## 0. Implemented in EDHR-002B

- **Not built here:** in-person patient confirmation and the `verified` status (gated 002C-V, DEC-034; the database still refuses it),
  merge and relationships (built in the 002C directory, Issue #47: `canonical_patient_id` moves only through a merge,
  relationships are labels without authority), clinical enforcement (003).
- **002C additions (Issue #47, DEC-033):** directory search uses `patients.search_normalize` — the same folding as below
  plus lower case — for search only. A merged record accepts no new contact, grant, relationship, staff booking or
  online booking; its existing grants answer for its own bookings only and are never copied to the canonical record.
  Public resolution never picks a merged record among several holders; a sole merged holder is flagged for review.
- **Name matching:** exact equality after NFC composition, collapsing white space, removing Arabic diacritics and
  tatweel, and folding أ إ آ ٱ → ا, ى → ي, ة → ه. Letter case, ؤ and ئ are not folded.
- **Ambiguity after activation:** when several granted records match, none of them is chosen: a distinct provisional
  record is created, and repeats of that ambiguity reuse the record created for it.
- **Soft threshold:** `Patients:Identity:ProvisionalAlertThreshold` (default 5). Above it one open `phone_threshold`
  case per phone counts further uses.
- **Management proofs:** new proofs name no patient (`authority = grants`); earlier ones (`legacy`) stay limited to the
  patient they recorded, and one that recorded none authorizes nothing.
- **Administrative actions:** name correction, quarantine, phone change, revocation, recycled-number reassignment and
  case resolution, each with a reason, revalidated access and an audit row in the same transaction. Closing a case
  changes no record. Quarantine cannot be lifted in this release.
- **Evidence:** `patient_name_revisions` and `channel_changes` are append-only and readable only with patient
  permissions; reasons and names never reach logs or the access audit.
- **Application rollback** also refuses a quarantined or provisional record and an active contact that differs from the
  anchor. A record created by staff without a grant has no anchor and therefore closes the window.
- **Lock order:** staff account → booking policy → idempotency key → doctor schedule → phone lock(s) in ordinal order
  → patient row → grant row. Cancellation: (record, key) → grant → appointment → calendar entry. Subject: staff account
  → appointment → patient row. Public verification: challenge → phone → review-case key. Opening a review case is
  serialized per case key, because one record can be reached through two phones.

### Review remediation (Issue #44 Phase A, merged in PR #46)

Found by a source review of the merged EDHR-002B (PR #43, `56ddd9a`). That review is not an independent one; these
changes need the architect's independent review before merge.

- **Who holds a phone:** a record holds a phone through an active grant **or** an active contact. A contact never gives
  any access. Before activation no staff path (create, explicit grant on selection, phone change) adds a phone to a
  record while **another** record holds it in either way (`409 patients.phone_sharing_not_enabled`). Staff free the
  number by revoking it from the other record. The database trigger still enforces only the grant part.
- **The one exception:** a first online booking of a phone that only contact records hold must not fail or answer
  differently, so it creates its own record and grant as before. It also opens a review case
  (`legacy_ambiguous` / `contact_only_record`). The contact records get no grant and nothing is merged.
- **Phone change:** a change that names no granted old number never keeps other grants silently. When `oldPhone` is
  omitted, or names a number without a grant, and the record has a grant on another number: `409 patients.grant_decision_required` unless
  `keepOldGrant: true` with `keepOldGrantReason` (now accepted without `oldPhone`). To revoke, name the granted number
  (the default). A change that names a granted number keeps the record's other, separately granted numbers (architect decision, DEC-032). A
  keep with no other granted number to keep is accepted and records no kept reason. The change form lists the numbers
  that will keep access before staff confirm.
- **Quarantine after activation:** a new booking share-locks the record row (before the grant row) and refuses a
  quarantined record (`401 booking.verification_required`), including with a proof issued before the quarantine.
  Committed replays are unchanged. Before activation public booking still uses a quarantined sole record (§3).

## 1. Current behaviour (verified in source, base `4bed608`)

| Behaviour | Source |
|---|---|
| `patients.patients.phone_e164` is unique: one row per phone | `Patients/Persistence/PatientsDbContext.cs` |
| Public booking verification upserts by phone and **overwrites `full_name`** with the typed name, also for a staff-entered row (`registered_via` keeps its value) | `Patients/Otp/OtpService.cs` |
| Booking proof is bound to that patient id; one proof books once | `OtpService.cs`, Booking unique index |
| Management verification is read-only; the proof stores the patient owning the phone then (or none) and the reference hash | `OtpService.VerifyForManagementAsync` |
| Lookup/cancel require reference **and** `appointment.patient_id = proof.patient_id` | `Booking/Features/PatientSelfService` |
| Staff booking reuses the row by phone, never renames, and reports `enteredNameMatches` | `StaffPatientRegistry.cs`, `StaffBookingHandler.cs` |
| `appointments.patient_id`, reference, source and proof are immutable | Booking migration `StaffBooking` |
| Admin lists show the row's current name and phone | `IPatientContactReader` |
| OTP challenges and proofs are never purged | no delete path exists |

**Hazards for a medical record:** a family member booking with a shared phone renames the record; a recycled number
gives its new holder the old record's identity; history of previous names is not kept. **Existing rows therefore cannot
be assumed to represent one person.** Overwritten names and the typed names of reused staff bookings cannot be
reconstructed from stored data (only hashes exist), so the migration cannot detect ambiguity reliably and must not
claim to.

## 2. Target model

| Concept | Meaning | Grants |
|---|---|---|
| **Patient record** (`patients.id`) | One person's record; immutable id | — |
| **Contact point** | How to reach the patient (own, guardian or other) | Nothing |
| **Verified channel** (OTP proof) | The holder controlled phone P a moment ago | Nothing by itself |
| **Channel grant** (P → record) | P may create and self-manage bookings under this record | Booking self-service only |
| **Relationship** | Guardian, dependent, family, emergency | Nothing by itself |
| **Appointment booking record** | `appointments.patient_id`: whom the booking was filed under | Immutable |
| **Appointment subject** | Who the visit is actually for, if staff recorded it | Clinical linking |
| **Canonical record** | Merge target of a record | Clinical read clustering |
| **Staff permission** | Role-based | The only path to clinical data |

There is no public clinical portal. No public response ever contains a patient name, record number, record count or
anything about another family member.

## 3. Public booking resolution (after a successful booking OTP)

Inside the verification transaction, under challenge row lock then `patients.channel:{P}` lock. `N` is the typed name;
comparison is exact equality after normalization (whitespace, diacritics, tatweel, alef/ya/ta-marbuta variants).
`G` = records with an active grant for `P` that are not quarantined.

**Legacy column rule.** During the transition `phone_e164` is a nullable *anchor*: at most one record per phone holds
it (the existing unique index stays until the column is dropped). New code finds records through grants, not through
this column. Revoking or moving a phone clears the anchor on the old record in the same transaction, so a new holder
can be registered cleanly. Before **phone-sharing activation** (§7) a phone has **at most one active grant**, and the
commands refuse a second record or grant for it (`409 patients.phone_sharing_not_enabled`). After activation, further
records may share the phone and keep `NULL` in the anchor.

| Case | Before phone-sharing activation | After activation |
|---|---|---|
| No active grant for P (never used, or revoked) | Create record (`unverified`), contact, grant (source `otp`), anchor — as today | same (anchor only if free) |
| `G` has exactly one canonical cluster whose record name matches N | Use that record. **No rename** | same |
| Otherwise (no match, ambiguous, or only quarantined) | Use the sole record granted to P **without renaming** (even if quarantined: a second record is not yet allowed); open a `name_mismatch` or `legacy_ambiguous` case with the declared name | Create a `provisional` record with N, grant P, open a `provisional_booking` case |

Details:

- When several records of one matching cluster hold grants, use the canonical record if it has one, otherwise the most
  recently granted matching record. A grant is created only together with a record created by this same resolution.
- Repeated verifications with the same new name reuse the same provisional record (it now matches).
- Rate limits are unchanged. A cap on open provisional records per phone is a configuration decision (OD-ID-04); what
  happens at the cap is OD-ID-06.
- The OTP response is identical in every case.

**Compatibility change needing owner approval (OD-ID-01):** public verification stops renaming. The existing test
`Management_verification_never_creates_or_renames_a_patient_while_booking_verification_still_upserts` pins today's
rename and would be changed deliberately. Option rejected: keep renaming records that have no clinical data — it makes
identity depend on a race between a booking and the first clinical entry, and still corrupts family records.

## 4. Staff booking

| Request | Records holding the phone (active grant or contact) | Result |
|---|---|---|
| No `patientId` (legacy shape) | 0 | Create, grant (as today) |
| No `patientId` | exactly 1 | Reuse, no rename, `enteredNameMatches` as today |
| No `patientId` | 2 or more | `409 patients.selection_required` |
| `patientId` | selected record | Use it. A grant for the entered phone is added only if staff tick "allow this phone to manage" (needs `patients.channel.manage`) or it already exists |
| `createNewPatient` | any | New record after duplicate acknowledgement (post-activation if the phone is taken) |

A booking filed under a record that has **no** grant for the entered phone (explicit selection without ticking the
option) has no online self-service; the staff screen says so, and the patient manages it by calling the clinic.

The v1 and v2 idempotency fingerprints stay byte-identical for requests without the new fields; new fields use a new,
length-framed domain prefix (the MVP-014 technique), so existing records keep replaying.

## 5. Self-service ownership

A proof (booking or management) with challenge phone `P`, created at `t`, may act on appointment `A` only if:

1. (management) the reference hash matches; and
2. a grant `(P, A.patient_id)` exists with `granted_at <= t`; and
3. that grant is not revoked at the time of use (share-locked inside write transactions).

`A.patient_id` is used literally: **merge and subject assignment neither widen nor remove self-service access.**

| Situation | Result | Compared with today |
|---|---|---|
| Legacy booking, same phone | Allowed (backfilled grant) | Same |
| Old unexpired proof across migration | Allowed (backdated grant) | Same |
| Management proof issued before any record existed | Nothing | Same |
| Grant added after the proof | That proof gains nothing; verify again | Stricter |
| Phone revoked | Lookup and new cancellation `404`; outstanding booking proof cannot book (`401 booking.verification_required`) | New |
| Committed booking replay with the same key and proof | Replayed as today (no personal data in it) | Same |
| Committed cancellation replayed with the proof that committed it | Replayed, even if that proof expired or its grant was revoked | Same |
| Committed cancellation replayed with another proof | Replayed only if that proof has a grant under rules 2 and 3 (see below) | Stricter |
| Record merged | Original phone still manages its own bookings only | Same |
| Subject reassigned to a child | Booking phone still manages it | New concept |
| Shared phone, family bookings | Holder of the phone manages each booking **by its reference**; there is no list | Same one-booking rule |
| Patient changed phone, staff granted new one | New phone manages old and new bookings of that record | New |

The 6-hour cancellation rule, versions, `404` equivalence, `no-store` and rate limits (DEC-022) are unchanged. A shared
phone holder who knows a relative's reference can see and cancel that one booking — exactly what the same phone allows
today; whether adults sharing a phone need separation is OD-ID-03.

### Cancellation replay (proposed, Issue #41)

Today the cancellation receipt is found by the proof's patient id and the idempotency key; the proof id stored on the
receipt is not compared. With grants a proof no longer stands for one patient id, and a replay must still answer after
revocation, so the rule has to be explicit:

- The booking record comes from the appointment found by the proof-bound reference (`patient_id` is immutable). The
  receipt stays keyed by `(patient_id, key)`, so receipts written before the migration remain reachable.
- A stored receipt is considered only if **either** the presented proof is the one recorded on the receipt, **or** the
  presented proof passes rules 1–3 for that record now. Expiry is not required for a replay, as today.
- Otherwise the receipt is ignored and the request is judged as a new cancellation, which that proof cannot pass:
  `401 booking.manage_verification_required` if it has expired, else `404 booking.manage_booking_not_found`. A changed
  fingerprint therefore does not reveal that the key exists.
- For a considered receipt nothing else changes: the same fingerprint within retention is replayed; a different one is
  `409 booking.idempotency_key_conflict`.
- A new cancellation always needs an unexpired proof and the share-locked grant check.

Booking creation already requires the same proof for a replay and is unchanged.

## 6. Contact change, reassignment, guardians and minors

- **Phone change (FR-IDN-07):** one transaction after in-person verification: end old contact, add new contact and
  grant, revoke old grant (default), and move the legacy anchor to the new number while that column exists. If another
  record holds a grant for the new number before activation: `409 patients.phone_sharing_not_enabled`.
- **Recycled number:** revoke all grants of that phone and clear its anchor; the new holder gets a new record on first
  booking.
- **Notifications:** pending confirmations resolve the record's current booking contact at dispatch time, so an ended
  number receives nothing. A record without any phone is skipped and left pending, never reported as sent.
- **Minors / dependents:** own record; relationship to the guardian; a guardian phone as contact and grant. At majority
  or custody change staff review grants (no automatic age rule until OD-LEG-02).
- **Explicit selection:** staff always choose the record; the UI shows record number, name and age to disambiguate.
- **In-person confirmation (FR-IDN-05, 002C-V, not built):** `unverified`/`provisional` → `verified` when a doctor or
  clinic_admin confirms in person the name, exact DOB and sex the patient states (method
  `in_person_patient_confirmation`; no identity document). `verified` is operational confirmation, not legal identity.
  Whether it is required before any clinical write is OD-VER-08 ([VERIFICATION_AND_GUARDIANSHIP §2.7](VERIFICATION_AND_GUARDIANSHIP.md#27-downstream-use-what-verified-may-and-may-not-prove)).

## 7. Migration and rollout

| Phase | Action | Rollback |
|---|---|---|
| 0 | Dry-run report (counts only, no personal data in output): patients, appointments per patient, patients with more than one open booking, staff bookings with `reused` registration, records created by each source. Signals for review priority, **not** proof of ambiguity | n/a |
| 1 | Maintenance window; verified backup; rehearse on a restored copy with the regression matrix; apply M1–M3; deploy code that resolves through grants (no `ON CONFLICT` dependency); verify assertions | [Application rollback](#application-rollback-proposed-issue-41) (schema is additive), only while all its conditions hold |
| 2 | Normal operation, legacy-compatible except no rename. Staff verify identities at visits and work review cases | The same conditions, checked at the time of rollback |
| 3 | Owner-run **phone-sharing activation**: previewed, confirmed, audited, one-way (database trigger) | Forward only |
| 4 | Contract cleanup in a later release: drop the legacy column and its index | Forward only |

Old and new application versions never run together: the rollback conditions are checked with the application stopped.

### Application rollback (proposed, Issue #41)

A rollback target is a build without EDHR-002B that keeps EDHR-002A role enforcement (base `53465c9` or later). A
build from before EDHR-002A is **never** a rollback target. With the application stopped, the runbook allows a rollback
only when all of these hold:

1. Phone-sharing activation has not happened.
2. Every record has a `phone_e164` anchor, and the record's active grants are exactly one grant, for that same phone.
3. At least one proof lifetime (`Patients:Otp:ProofLifetimeMinutes`) has passed since the application stopped. The old
   build checks no grants, so it would honour an unexpired proof whose grant was revoked.

If condition 1 or 2 fails, recovery is roll-forward only.

"No `NULL` anchor" alone is not enough. A record may be granted a second phone (§4), or keep its old grant after the
anchor moved (§6). The old build finds no anchor for that phone, so its next booking creates another record, which the
compatibility trigger also grants: two active grants on one phone before activation. The phone also stops managing the
first record's bookings. Both actions are ordinary staff work, so the window may close early (OD-ID-08).

A rolled-back build also renames records on public verification again, including records staff verified or corrected,
and ignores identity status. Clinical features must be paused with it. Whether that is acceptable is OD-ID-08.

### Quarantine and reconciliation

Ambiguous legacy identities are never guessed. Two levels of holding:

- **Clinical hold on every legacy record:** each starts `unverified`, so nothing clinical can be written and no legacy
  booking is attributed to a person until authorized staff verify it. This is the safeguard for ambiguity that cannot
  be detected.
- **Review cases for detectable signals:** after M2 an owner-run command opens `legacy_ambiguous` cases, obtaining
  booking signals through a Booking contract (e.g. overlapping or several open appointments on one record, records
  mixing online and `reused` staff bookings). The exact signals are confirmed from the dry run.

A record is set `quarantined` (staff action on a review case) when staff find that it mixes people, e.g. conflicting
names or ages. While quarantined: no clinical writes and no new grants; after
activation public booking does not attach to it (before activation it must, and opens a case). Existing bookings and
their self-service stay as they are unless staff revoke a grant.

Resolution, always explicit and audited, never guessed:

1. Confirm the record belongs to person A (verify).
2. Register records for other family members.
3. For future (`confirmed`/`checked_in`) appointments, set the appointment subject.
4. Past appointments stay filed under the original record and are shown as **"booked under this record — subject
   unconfirmed"** until a doctor links an encounter to the right person (standalone, citing the reference, if the
   subject can no longer be changed).
5. Adjust grants.

No appointment, reference, status history, proof or idempotency row is rewritten or deleted.

## 8. Concurrency

| Flow pair | Protection |
|---|---|
| Two public verifications, same phone | Phone advisory lock: one record per (phone, normalized name) |
| Public verification vs staff booking | Same phone lock before lookup/insert; staff booking takes it after the schedule lock; verification holds no booking lock (no cycle) |
| Booking commit vs grant revocation | Grant re-checked and share-locked in the booking transaction |
| Cancellation vs revocation | Same |
| Merge vs booking | Booking attaches to `patient_id` literally; allowed even if merged (clinical reads cluster) |
| Merge vs merge / clinical write | Row locks in ascending id order |
| Old code vs new schema (phase 1 rollback) | Compatibility trigger gives inserted rows a number, contact and grant |

## 9. Compatibility and regression matrix

| # | Existing behaviour | Expected after EDHR-002B | Test |
|---|---|---|---|
| R1 | Public booking, new phone | Same API, same receipt; record + grant created | existing + new |
| R2 | Public booking, known phone, same name | Same record | new |
| R3 | Public booking, known phone, different name | **Changed:** no rename; flagged (pre) / provisional (post) | updated test, owner-approved |
| R4 | Response indistinguishability of OTP send/verify | Unchanged | existing + new |
| R5 | Idempotent booking replay, including expired proof | Unchanged | `ReplayAfterProofExpiryTests` |
| R6 | One proof books once | Unchanged | existing |
| R7 | Lookup/cancel by reference + phone + OTP, legacy booking | Unchanged | `PatientSelfServiceTests` + migrated-data test |
| R8 | 404 equivalence for wrong reference/phone | Unchanged | existing |
| R9 | Management verification never creates or renames | Unchanged | existing |
| R10 | Staff booking create/reuse, no rename, receipt fields | Unchanged for ≤ 1 record | `StaffBookingTests` |
| R11 | Staff booking replay of pre-migration key | Unchanged (fingerprint) | fingerprint vector test |
| R12 | Immediate booking rules (DEC-026) | Unchanged | `ImmediateStaffBookingTests` |
| R13 | Calendar, lifecycle, reschedule, no-show, blocks, settings, reports | Unchanged | existing suites |
| R14 | Overlap exclusion and race tests | Unchanged | existing |
| R15 | OTP/booking fail closed without provider | Unchanged | existing |
| R16 | Outbox payloads hold ids only; nothing sent without provider | Unchanged | existing |
| R17 | Admin list shows patient name and phone | Same, phone may be absent | updated contract test |
| R18 | Shared phone: A's grant never exposes B's data or existence | New | negative tests |
| R19 | Revoked / reassigned phone cannot see or cancel old bookings | New | negative tests |
| R20 | Migration of a populated database: ids, references, counts identical; rollback rules | New | migration tests |

## 10. Known limits

- Name matching is a heuristic used only to choose among records the same phone is already allowed to use; staff
  verification remains the safeguard before clinical data.
- Before activation, family bookings still share one record (flagged), so activation should not be delayed.
- Provisional records can accumulate from spelling variants; reconciliation workload must be monitored (OD-ID-04).
- Past bookings of mixed legacy records may never be attributable; they stay labelled "subject unconfirmed".
