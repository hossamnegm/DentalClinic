# Implementation roadmap (002A/B/C and V-1 merged; V-2 implementation in review; guardian and clinical slices deferred)

Each item needs its own approved GitHub Issue, branch and Draft PR. Test ids refer to
[ACCEPTANCE_CRITERIA](ACCEPTANCE_CRITERIA.md); decisions to [OPEN_DECISIONS](OPEN_DECISIONS.md).

## 1. Order and dependencies

```mermaid
flowchart TD
  A[002A Authorization foundation] --> B[002B Identity migration and booking compatibility]
  B --> C[002C Directory, demographics, family, merge]
  C --> CV[002C-V In-person patient confirmation, guardian authority - gated]
  CV --> D[003 Medical history, alerts, encounters]
  D --> E[004 Odontogram and periodontal]
  D --> F[005A Private attachments]
  F --> G[005B Consents]
  E --> H[006A Plans, follow-ups, timeline]
  G --> H
  D --> I[006B Prescriptions]
  H --> J[006C Legacy import dry run]
  H --> K[007 Integration, security, E2E]
  I --> K
  J --> K
```

**Why the splits:** 002 is split because the authorization refactor (touches every staff route) and the identity
migration (touches booking and existing data) are separate high-risk changes that need separate review; 005 separates
the file-security surface from legally gated consent; 006 separates legally gated prescriptions and the optional import.

**Cross-slice rule:** a link or source that points at something built later (encounter → plan item and follow-up,
attachment → plan or consent, consent → plan, prescription in the timeline, last-encounter date in the profile) is added
by the slice that introduces the target, with its own tests. A timeline source that arrives after 006A (006B) extends
the timeline in 006B.

## 2. Work items

### EDHR-002A — Authorization foundation
- **Status:** implemented under Issue #39 (DEC-030), merged in PR #40.
- **FR:** AUTH-01, AUTH-02 (association only), AUTH-03, AUTH-04. **Depends on:** OD-AUTH-01, 02, 04, 07 (decided).
  OD-AUTH-03, 05, 06 and 08 do **not** block it; they gate 003, 002C, 003 and 005B.
- **Backend:** IdentityAccess.Contracts; role assignments; doctor links; one permission on every existing route; session
  validator change; doctor-scoped calendar blocks; CLI; access audit and read API; boundary tests.
- **Frontend:** `permissions` in session, permission guard, navigation, no-permission page, audit viewer
  (`/admin/audit`, owner only, read only).
- **DB:** M1 `StaffPermissions`.
- **Permissions:** the operational matrix; patient and clinical names stay reserved.
- **Migration:** backfill `clinic_admin`; existing behaviour identical.
- **Deferred to the owning slices:** `clinical.doctor_link_required` and author-from-link (003).
- **Acceptance/tests:** AC-AUTH-01…04; route enumeration; role × route matrix; session invalidation; migration up/down.

### EDHR-002B — Stable identity, channel grants, booking compatibility
- **Status:** implemented under Issue #41 (DEC-031), merged in PR #43 (`56ddd9a`); not deployed; production migration
  and phone-sharing activation are not approved. A later source review (Issue #44 Phase A, DEC-032) confirmed four open
  review notes; their remediation (Issue #45) was merged by the owner in PR #46. Production migration and activation
  remain unapproved.
- **FR:** PAT-01, IDN-01…IDN-08, **except** formal identity verification in IDN-05 (moved to 002C).
- **Backend:** Patients identity model, resolution, grants, contracts (contact reader, proof authorization in the
  caller's transaction, staff registry, record guard); Booking subject, cancellation and commit checks; dry-run report,
  review cases, rollback check and a closed activation command.
- **Frontend:** staff booking explicit selection, visit subject, record page (lookup, correction, quarantine, phone
  change), minimal review queue.
- **DB:** M2 `PatientIdentityFoundation`, M3 `AppointmentSubjects`.
- **Permissions:** `patients.read` (lookup and minimum record only), `patients.channel.manage`,
  `patients.identity.verify` (no verification yet), `appointments.subject.assign`.
- **Migration:** [runbook](ROLLBACK_RUNBOOK.md); rehearse on a restored synthetic dataset.
- **Acceptance/tests:** AC-PAT-01, AC-IDN-01…08 in the revised scope; R1–R20.

### EDHR-002C — Directory, demographics, family and merge (nonclinical part)
- **Status:** complete for the approved nonclinical scope. Implemented under Issue #47 (implements #44, DEC-033);
  reviewed head `69bbbca` merged by the owner in PR #48 (`f202ff3`). Evidence: backend 788/788, Angular 244/244, browser
  checks 32/32; owner functional acceptance 7/7 scenarios. Issues #44 and #47 closed. CI not run (billing). Synthetic
  data only; not deployed; no production migration. Deferred items moved to 002C-V and 003 (below).
- **FR:** PAT-02…PAT-10 within the approved nonclinical scope (OD-PAT-03 technical part, OD-AUTH-05, OD-LEG-02 labels
  only). **Depends on:** 002B.
- **Backend:** search, registration, duplicates, relationships, archive, revisions, merge/reversal; Booking batched
  patient appointment summaries; booking refused under a merged record.
- **Frontend:** directory, register, profile, merge pages.
- **DB:** M4 `PatientDirectoryFoundation` (Patients schema; `pg_trgm`; generated `search_name`).
- **Permissions:** `patients.write/archive/merge`; `patients.read` widened to the bounded directory and profile.
- **Acceptance/tests:** AC-PAT-02…10 as applicable; Arabic search cases; merge concurrency; no grant widening.

### EDHR-002C-V — In-person patient confirmation and guardian legal authority (activation off)
- **Status (2026-12-28, DEC-035):** V-1 backend merged in PR #53; its review fixes and additional regression tests
  merged in PR #54, starting `main` `c0334bc`. The owner authorized V-2 UI implementation in the project conversation.
  V-2 is implemented for Draft review: confirmation panel/dialogs, optional sex selectors, merge comparison, role
  visibility and stale-response handling. Evidence and outstanding checks: [V2_VALIDATION](V2_VALIDATION.md).
  The confirmation gate remains off. G-1 guardian backend and G-2 guardian UI remain deferred under their existing
  decisions. The owner's reported dentist/counsel approvals retain their recorded attribution; no new approval is
  inferred from this implementation.
  QR check-in is a separate backlog item (Issue #51), not part of 002C-V.
  EDHR-003 needs **all four** approved and complete (DEC-033); a narrower prerequisite needs owner decision OD-SCOPE-01.
- **FR:** the confirmation part of IDN-05 (`verified` transition, sex, exact DOB, method `in_person_patient_confirmation`) and the
  legal-authority part of FR-PAT-04 (authority flag, evidence, age rules).
- **Depends on:** 002C; professional-approval record in the design §8; OD-LEG-02 for G-1. The database gate remains
  closed outside authorized automated tests, and no family relationship carries authority.
- **Acceptance/tests:** AC-IDN-05 (verification), the verified-record parts of AC-PAT-03 and AC-PAT-10, guardian
  authority parts of AC-PAT-04 and AC-CON-02; AC-VER-01…16, AC-VMIG-01, AC-VREG-01 (V-1), AC-VE2E-01 (V-2), AC-GRD-* (G-1/G-2).

### EDHR-003 — Medical history, alerts, encounters
- **FR:** MH-01…04, ENC-01…05. **Depends on:** 002C **and 002C-V** (blocked until both are approved and complete); OD-CL-03, OD-CL-04, OD-CL-05, OD-AUTH-03, OD-AUTH-06.
- **Backend:** `ClinicalRecords` module and contracts; history, encounters, amendments; Patients gate and Booking link
  contracts; immutability triggers.
- **Frontend:** header, alert banner, history, encounter editor, appointment-dialog link.
- **DB:** M5 (`clinical` core).
- **Permissions:** `clinical.read/write/finalize/amend` + doctor link.
- **Migration:** new schema only.
- **Acceptance/tests:** AC-MH-*, AC-ENC-*; clinical authorization negatives; amendment tests; cancel-vs-finalize and
  merge-vs-write races; a Booking test pinning that `in_progress`/`completed` cannot become cancelled/no-show.

### EDHR-004 — Odontogram and periodontal chart
- **FR:** ODO-01…04, PER-01, PER-02. **Depends on:** 003; OD-CL-01, OD-CL-02.
- **Backend:** observations, projections, perio exams, comparison. **Frontend:** chart, table view, perio grid.
- **DB:** chart and perio tables. **Permissions:** `clinical.*`. **Migration:** additive.
- **Acceptance/tests:** AC-ODO-*, AC-PER-*; tooth/surface validation; keyboard and RTL/LTR chart checks.

### EDHR-005A — Private attachments
- **FR:** ATT-01…06. **Depends on:** 003 (004 optional for tooth links); OD-ST-01…04.
- **Backend:** storage abstraction, local adapter, scanner abstraction (fail closed), encryption, streaming,
  cleanup and reconciliation jobs. **Frontend:** upload, status, preview, download.
- **DB:** stored objects, attachments, links. **Permissions:** `clinical.attachments.*`.
- **Migration:** additive; backup/restore runbook.
- **Acceptance/tests:** AC-ATT-*; **file leakage negative tests** (other patient, other role, unscanned, rejected,
  guessed key, cached response), malicious samples (synthetic/EICAR), crash between steps, restore drill.

### EDHR-005B — Consents
- **FR:** CON-01…04. **Depends on:** 005A; OD-LEG-03, OD-AUTH-08. Disabled for a kind without an approved template.
- **Backend/Frontend:** templates, records, withdrawal, print. **DB:** consent tables.
- **Permissions:** `consent.record`, `consent.templates.manage`, `clinical.print`. **Migration:** additive; no seeded
  legal text.
- **Acceptance/tests:** AC-CON-*; immutability; guardian rules with synthetic templates.

### EDHR-006A — Treatment plans, follow-ups, timeline
- **FR:** TP-01…04, FU-01, FU-02, TL-01. **Depends on:** 004, 005B; OD-NOT-01 for reminders only.
- **Backend:** plans, decisions, progress, follow-ups, timeline with Booking history contract. **Frontend:** plans,
  follow-up list, timeline. **DB:** plan and follow-up tables (outbox only with reminders).
- **Permissions:** `clinical.*`, `followups.manage`. **Migration:** additive.
- **Acceptance/tests:** AC-TP-*, AC-FU-*, AC-TL-01; no-leak timeline tests per role; cursor stability.

### EDHR-006B — Prescriptions
- **FR:** RX-01…04. **Depends on:** 005A (stored documents), 003; OD-LEG-04, OD-RX-01. Disabled in production until
  approval.
- **Backend:** drafts, issue snapshot, PDF, cancel/replace. **Frontend:** form, review, print.
- **DB:** prescription tables. **Permissions:** `clinical.prescribe`, `clinical.print`. **Migration:** additive.
- **Acceptance/tests:** AC-RX-*; immutability; Arabic PDF visual checks; fail-closed allergy loading.

### EDHR-006C — Legacy import (dry run first)
- **FR:** IMP-01, IMP-02. **Depends on:** 006A; OD-IMP-01. Synthetic data only; no real import.
- **Backend:** parse, validate, report, reconcile, apply. **Frontend:** upload, report, decisions.
- **DB:** import tables. **Permissions:** `import.run` (+ `clinical.write` for clinical rows). **Migration:** additive.
- **Acceptance/tests:** AC-IMP-*; idempotent apply; no-write dry run; formula-injection and encoding cases.

### EDHR-007 — Integration, security and end-to-end verification
- **FR:** all (verification only; defects are fixed in the owning slice's code with tests).
- **Depends on:** all enabled slices.
- **Scope:** E2E journeys; full role × route × object matrix; IDOR sweep; log and browser-storage sentinel tests;
  upload security review; performance on synthetic volume; accessibility with a screen reader; backup/restore and
  migration rehearsal; go-live checklist evidence.
- **DB/Migration:** none expected. **Permissions:** verification of the matrix.
- **Acceptance/tests:** AC-X-01…06.

## 3. Cross-cutting definition of done

Per item: migrations reviewed with data-preservation evidence; real-PostgreSQL tests (not skipped) for constraints and
races; existing suites pass; boundary tests updated; API contract and stable error codes pinned; synthetic data only;
logs checked; docs and decision log updated; Draft PR with honest results; owner merges.

## 4. Go-live gate (not a work item an agent can complete)

Clinical modules stay disabled in production until the owner records: legal review, dentist approval of conventions,
storage/key/scanner/backup choices, restore drill, MFA decision, privacy notice, and
[SECURITY §10](SECURITY_AND_PRIVACY.md#10-go-live-prerequisites-all-must-be-evidenced).

## 5. Deferred enhancements

Diagnostic DICOM viewer; large multi-file CBCT upload; electronic signatures; diagnosis/procedure coding systems;
billing; patient portal; per-doctor record segmentation; break-glass; in-app account administration; OCR; reminders
beyond follow-ups; analytics.
