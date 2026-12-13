# EDHR acceptance criteria (proposed)

For implementation items. Executed so far: AUTH (002A), the 002B identity criteria and the 002C nonclinical patient
criteria, each within the scope and with the deferrals stated in its section; **no clinical criterion has been
executed**. Levels: **U** unit, **I** real-PostgreSQL integration,
**A** API/contract, **C** concurrency, **W** web unit, **E** end to end, **M** manual/professional review. `AC-<area>-<n>`
matches `FR-<area>-<n>`. Every API criterion also asserts the stable status + `code` pair.

## 1. EDHR design slice (this issue)

| Id | Criterion |
|---|---|
| AC-D-01 | The eleven documents exist under `docs/edhr/` and root PRD/architecture record the scope expansion without rewriting historical decisions |
| AC-D-02 | Every requirement has an id and a criterion here, and states (itself or through the shared conventions of REQUIREMENTS §1) its field classes, workflow, validation, errors, authorization and concurrency |
| AC-D-03 | Every requirement is assigned to one backlog item |
| AC-D-04 | Owner-approved goals, proposals, clinical/legal decisions and deferrals are distinguished |
| AC-D-05 | No application code, migration, workflow, contract or configuration changed |

## 2. Authorization (EDHR-002A)

| Id | Criteria | Level |
|---|---|---|
| AC-AUTH-01 | Each route has exactly one permission; unmapped route fails the test and startup. Each single role gets exactly the matrix result on every route. `clinic_admin`, `owner`, `receptionist` get 403 on every clinical route. Account without roles cannot use any route | A, I |
| AC-AUTH-02 | Doctor role without link: clinical write → `403 clinical.doctor_link_required`. Two active links impossible (concurrent attempts: one wins). Author is taken from the link, a body `doctorId` is refused | A, I, C |
| AC-AUTH-03 | Migration gives every account only `clinic_admin`; existing admin behaviour unchanged. Grant/revoke/link end live sessions on the next request; commands are idempotent, previewed and audited; last `accounts.manage` holder cannot be removed; down migration rules hold | I, A |
| AC-AUTH-04 | Read, search, download, print, change and denial each produce one audit row without content or search term; audit insert failure → `503 audit.unavailable` and no data; UPDATE/DELETE refused by the database; only `audit.read` can query | I, A |

002A applicability (Issue #39, DEC-030):

- AC-AUTH-01: no clinical route exists yet, so the clinical `403` part is verified by the owning slices.
- AC-AUTH-02: 002A covers link uniqueness (also concurrent) and the doctor calendar-block scope
  ([REQUIREMENTS FR-AUTH-02](REQUIREMENTS.md#2-authorization-and-audit)). `clinical.doctor_link_required` and
  author-from-link move to 003. Link conflicts are CLI refusals (no HTTP `409` exists, the CLI is the only writer).
- AC-AUTH-04: download and print do not exist yet. Tests: `StaffAuthorizationTests`, `DoctorCalendarScopeTests`,
  `StaffAccountCliTests`, `AccessAuditTests`, `IdentityAccessMigrationTests`, `permissions.spec.ts`.

## 3. Patients (EDHR-002B / 002C)

| Id | Criteria | Level |
|---|---|---|
| AC-PAT-01 | All legacy rows get unique numbers in creation order; ids unchanged; number and id updates refused; 50 concurrent registrations give 50 distinct numbers | I, C |
| AC-PAT-02 | Minimal registration works without a booking; missing name/contact refused by field; replay returns the same record; concurrent same-phone registrations surface each other | A, C |
| AC-PAT-03 | Profile edit with stale version → 412 and no change; verified record cannot drop DOB/sex; merged record edit → 409 with canonical id | A, I |
| AC-PAT-04 | Guardian and emergency contact grant no booking or clinical access; ending keeps history; self-relationship and second primary contact refused | A, I |
| AC-PAT-05 | Arabic variants match; short terms refused; at most 50 per page, no total; terms absent from URL, logs and audit; keyset stable under inserts; rate limit applies | A, I |
| AC-PAT-06 | Age correct at birthday and leap-day boundaries in the clinic zone; estimated flagged; summaries batched (no per-row calls); doctor-only encounter date absent for others; failure shows "unavailable" | U, A, W |
| AC-PAT-07 | Archived hidden by default, appointments and grants unchanged, reactivation works, both audited | A |
| AC-PAT-08 | Candidates by each rule; create without acknowledgement → 409; new candidate invalidates acknowledgement; nothing auto-linked | A, C |
| AC-PAT-09 | Merge moves no row; canonical cluster reads both; new records and demographic edits on the source refused, amendments keep the origin id; grants not widened (negative self-service test); concurrent opposite merges: one wins, no cycle; reversal restores clustering and lists later records; non-doctor → 403 | I, A, C |
| AC-PAT-10 | Every change appends a revision with actor; reason required for verified identity fields; history immutable | I, A |

**EDHR-002C status (Issue #47, DEC-033): nonclinical part complete, merged in PR #48 (`f202ff3`); owner functional acceptance 7/7.** Tests:
`DirectoryApiTests`, `DirectoryMergeTests`, `DirectoryConcurrencyTests`, `DirectoryRemediationTests`, `DirectoryMigrationTests` (real PostgreSQL), `StaffAuthorizationTests`
(route × permission), `directory-pages.spec.ts` (Angular). Deferred and **not passed**:

- To 002C-V (OD-PAT-02, OD-LEG-02): AC-PAT-03 "verified record cannot drop DOB/sex", AC-PAT-10 "reason required for
  verified identity fields" (no record can be verified; a reason is optional on demographics and required for ending a
  contact or relationship, archive, reactivate, merge and reversal), AC-PAT-04 guardian legal authority, AC-IDN-05
  verification.
- To 003: AC-PAT-06 "doctor-only encounter date"; AC-PAT-09 "amendments keep the origin id" (no clinical rows exist).
- AC-PAT-06 "estimated flagged": the age is returned with `dobPrecision`; the UI labels an estimated age.
- Not built: sex and occupation fields (OD-PAT-02, OD-PAT-03), browser end-to-end journeys (no browser test tooling in
  the repository; route guards and pages are covered by Angular unit tests only).

Merge-dependent no-widening (AC-IDN-06 "merge widens nothing") is covered by `DirectoryMergeTests`.

The 002C-V criteria are in [VERIFICATION_AND_GUARDIANSHIP §5](VERIFICATION_AND_GUARDIANSHIP.md#5-acceptance-criteria-technical-acceptance-only)
(Issue #49): AC-VER-01…16, AC-VMIG-01 and AC-VREG-01 define slice V-1 (in-person patient confirmation, revised
2026-12-13, DEC-034) and are not executed; V-1 stays on hold until the dentist and counsel approvals of §8.6 there.
AC-GRD-* and AC-VE2E-01 belong to later slices. A backup/restore drill on populated synthetic data was not separately evidenced in PR #48; it stays with
AC-X-06 (007).

## 4. Identity (EDHR-002B)

Merge-dependent parts (AC-IDN-06 "merge widens nothing") were deferred to 002C and are covered there (Issue #47).

| Id | Criteria | Level |
|---|---|---|
| AC-IDN-01 | After activation two records share a phone with independent ids and histories; changing a phone changes no id or appointment | I |
| AC-IDN-02 | Verified OTP without grant reveals and permits nothing; duplicate active grant impossible; grant columns immutable except revocation | I, A |
| AC-IDN-03 | Matrix of IDENTITY §3 before and after activation; no rename in any case; responses identical (shape, status) across cases; 20 concurrent verifications of one phone+name create one record; quarantined case behaves as specified | A, I, C |
| AC-IDN-04 | ≤ 1 holder without `patientId` behaves as today; ≥ 2 → `409 patients.selection_required` without names; historic fingerprint vectors unchanged; selected record gets no grant unless requested with permission | A, I |
| AC-IDN-05 (002B) | Subject assignment only while `confirmed`/`checked_in`, reason when it differs, append-only, record not quarantined; booking `patient_id`, reference, proof and status history never change; concurrent status change vs subject change serializes; legacy bookings show "subject unconfirmed"; administrative name correction (versioned, in-person confirmation, protected evidence), quarantine and review queue; **no** `verified` status can be set | A, I, C |
| AC-IDN-05 (**deferred to 002C-V**, not passed) | In-person patient confirmation records method `in_person_patient_confirmation`, confirmed name, exact DOB, sex, actor and time; no identity document data (revised 2026-12-13, DEC-034; detailed in AC-VER-01…16) | A, I |
| AC-IDN-05 (**deferred to 003**, not passed) | Clinical write on a record not confirmed in person (not `verified`) → 409. Relying on in-person confirmation here needs OD-VER-08 (dentist) and counsel's answer under OD-LEG-01 | A, I |
| AC-IDN-06 | R5–R9, R18, R19: legacy booking and pre-migration proof work; proof older than a grant gains nothing; revoked grant → 404 / cannot book; committed replays still answer the committing proof, even expired or revoked; another proof gets a cancellation receipt only with a current grant (proposed, Issue #41); A cannot see B's booking with shared phone but wrong reference; merge widens nothing | A, I, C |
| AC-IDN-07 | Phone change is atomic; old phone loses access immediately; new phone manages old bookings; recycled-number holder gets a new record and sees nothing; revoke vs cancel race is deterministic | I, A, C |
| AC-IDN-REV (Issue #44) | Before activation no staff path adds a phone held (grant or contact) by another record; a first online booking beside a contact-only record answers identically, grants it nothing and opens a review case; no other grant survives a phone change without a named granted old number unless explicitly kept with a reason; after activation a new booking refuses a quarantined record, race-safe, and committed replays are unchanged | I, C |
| AC-IDN-08 | Populated synthetic migration: counts, ids, references identical; assertions enforced; down allowed/refused as specified; old-code insert gets number/contact/grant; activation one-way; quarantine blocks as specified; the application-rollback check refuses activation, a `NULL` anchor, a second-phone or kept old grant and an anchor without a grant (IDENTITY §7, proposed, Issue #41) | I |

## 5. Medical history and encounters (EDHR-003)

| Id | Criteria | Level |
|---|---|---|
| AC-MH-01 | Every category creatable; changes append revisions; no update/delete possible; stale version 412 | I, A |
| AC-MH-02 | "Not recorded" never rendered as absent; contradiction refused, including concurrently; source and clinician stored | A, W, C |
| AC-MH-03 | Only clinician-set alerts shown; non-clinical roles get no alert data in any response; load failure shows blocking warning | A, W |
| AC-MH-04 | Review snapshots revision ids; later change marks stale; stale review refused | I, A |
| AC-ENC-01 | Standalone and linked drafts; second live encounter per appointment refused under concurrency, allowed after discard or voiding; others cannot edit a draft; a draft with an issued prescription cannot be discarded | A, I, C |
| AC-ENC-02 | Wrong doctor, wrong patient, unattested match, confirmed/cancelled/no-show appointment each refused; linking changes no appointment column | A, I |
| AC-ENC-03 | Finalize freezes version and children (direct SQL refused); finalize on `checked_in` refused; cancel-vs-finalize race ends consistent; completion does not finalize; double submit yields one version | I, A, C |
| AC-ENC-04 | Amendment needs reason; original retrievable; one draft amendment; other doctor refused; voiding amendment removes effect from projections but stays visible | I, A, C |
| AC-ENC-05 | Optional vitals stored with units without interpretation; invalid tooth/surface refused; item keys stable across versions | U, A |

## 6. Charting (EDHR-004)

| Id | Criteria | Level |
|---|---|---|
| AC-ODO-01 | All 52 FDI codes accepted, others refused; O/I position rules; mixed dentition represented | U, I |
| AC-ODO-02 | Multiple findings per tooth; resolve changes current state, history kept; bridge needs two teeth | I, A |
| AC-ODO-03 | Planned and completed never alter observed state; layers distinguishable without colour | I, W, E |
| AC-ODO-04 | Amended finding reflected in current chart; as-of view shows superseded entry labelled | I, A |
| AC-PER-01 | Disabled without approved convention; blank ≠ 0; bounds enforced; keyboard entry order completes an arch without a pointer; dentist sign-off | A, W, M |
| AC-PER-02 | Differences correct; unmeasured shown; cross-patient comparison refused | U, A |

## 7. Attachments and consent (EDHR-005)

| Id | Criteria | Level |
|---|---|---|
| AC-ATT-01 | Link to another patient's encounter/plan/consent refused by API and database; upload replay creates one object | A, I |
| AC-ATT-02 | Spoofed type, oversize, archive, HTML/SVG refused; scanner absent/error/timeout → never readable; test malware rejected; no limits configured → disabled | A, I |
| AC-ATT-03 | No content in database; stored bytes encrypted; hash mismatch blocks download and alerts; no URL or key in any response | I, A |
| AC-ATT-04 | Receptionist, owner, clinic_admin, anonymous and wrong-patient route all refused; headers safe; preview has no metadata; every access audited | A, I |
| AC-ATT-05 | Kill between each step leaves a recoverable state; orphan and missing reports correct; removal keeps bytes; restore drill verifies hashes | I, M |
| AC-ATT-06 | Downloaded DICOM is byte-identical to upload | I |
| AC-CON-01 | Approved version immutable; unapproved cannot be used | I, A |
| AC-CON-02 | Paper method requires evidence of same patient; guardian signer requires relationship | A, I |
| AC-CON-03 | Withdrawal appends event, keeps original, visible everywhere used | A, W |
| AC-CON-04 | Summary lists correct versions and statuses; audited; Arabic layout reviewed | A, M |

## 8. Plans, prescriptions, timeline, follow-up, import (EDHR-006)

| Id | Criteria | Level |
|---|---|---|
| AC-TP-01 | Multiple plans; proposed version frozen; item keys stable | I, A |
| AC-TP-02 | Decisions append-only with decider; changed item pending again | I, A |
| AC-TP-03 | Cross-patient appointment link refused; link changes no progress | A |
| AC-TP-04 | Completing/attending an appointment changes nothing; progress only from finalized procedures; completion without one refused; no money fields exist | I, A |
| AC-RX-01 | Issue snapshots data; later patient/history change leaves it identical; direct SQL change refused; double issue yields one | I, A, C |
| AC-RX-02 | Arabic shaping and bidi verified; same stored bytes on reprint; generation failure keeps issue valid | I, M |
| AC-RX-03 | Cancel needs reason; replacement linked; cancelled marked in view and print | A, M |
| AC-RX-04 | Allergies and "not recorded" visible; load failure blocks issue; stale history 412; no suggestion/check features present | A, W, M |
| AC-TL-01 | Per role only permitted types; page sizes and cursors identical in shape whether hidden items exist; stable order with equal timestamps; foreign cursor refused; source failure → 503 | A, I |
| AC-FU-01 | Reception sees no clinical reason; link to other patient refused; cancelled link reopens; completion explicit | A |
| AC-FU-02 | Nothing sent or marked sent without configuration; payload has ids only | I |
| AC-IMP-01 | Dry run writes no patient/clinical rows (counts verified); per-row errors without echoing values | I, A |
| AC-IMP-02 | Unresolved rows block apply; changed plan refused; re-apply creates nothing; existing data never overwritten; records unverified with provenance | I, A, C |

## 9. Cross-cutting (EDHR-007)

| Id | Criteria | Level |
|---|---|---|
| AC-X-01 | Journey: online booking → check-in → verify → history → encounter → chart → file → plan → finalize → follow-up → timeline, synthetic data | E |
| AC-X-02 | Full IDOR sweep: every id parameter with another patient's id and each role | A |
| AC-X-03 | Sentinel values never in logs, URLs, outbox, problem details or browser storage | I, E |
| AC-X-04 | All pre-EDHR backend and web suites pass; matrix R1–R20 | I, A, W |
| AC-X-05 | Keyboard-only and screen-reader run of the clinician workflow; no horizontal overflow at 320 px except the chart's own scroll region | M, E |
| AC-X-06 | Migration and restore rehearsal on synthetic volume with recorded timings | M |

## 10. Traceability

| FR group | Acceptance | Backlog item |
|---|---|---|
| AUTH-01…04 | AC-AUTH-01…04 | 002A |
| PAT-01; IDN-01…08 | AC-PAT-01; AC-IDN-01…08 | 002B |
| PAT-02…10 | AC-PAT-02…10 | 002C |
| MH-01…04; ENC-01…05 | AC-MH-01…04; AC-ENC-01…05 | 003 |
| ODO-01…04; PER-01…02 | AC-ODO-*; AC-PER-* | 004 |
| ATT-01…06 | AC-ATT-01…06 | 005A |
| CON-01…04 | AC-CON-01…04 | 005B |
| TP-01…04; FU-01…02; TL-01 | AC-TP-*; AC-FU-*; AC-TL-01 | 006A |
| RX-01…04 | AC-RX-01…04 | 006B |
| IMP-01…02 | AC-IMP-01…02 | 006C |
| all | AC-X-01…06 | 007 |
