# EDHR open decisions

**Implementation update (2026-12-28, DEC-035):** V-1 and its follow-up are merged (#53/#54). The owner authorized
V-2 confirmation UI implementation; it is submitted for Draft review with [verification evidence](V2_VALIDATION.md).
The owner's statement that both dentist and counsel approvals were given remains recorded with its existing
attribution; no professional name or written approval is invented. Activation, guardian authority and clinical
readiness retain their separate gates.

Nothing here is decided unless marked as decided (Authorization). Each open row has a recommendation and the behaviour while undecided. "Blocks" is the first backlog
item that cannot finish without an answer. Deciders: **O** owner, **D** dentist, **L** qualified legal reviewer.

## Owner-approved already (Issue #37), not reopened

EDHR scope expansion as a goal; documentation-only EDHR-001; dentist-authored records; Arabic-first; modular monolith;
no automated diagnosis or dosing; no public clinical portal; no billing; `clinic_admin` gains no automatic clinical
privilege; receptionist excluded from diagnoses, images, medical history and prescriptions; no real import, paid
provider, deployment or auto-merge; synthetic data only.

## Identity and patients

**Owner technical approval (Issue #41, 2026-12-01, DEC-031)** for implementation in EDHR-002B, verified on synthetic
data only. It is **not** dentist approval, legal approval or permission to use any of this in production.

| Id | Owner-approved technical decision | Still open (gate) |
|---|---|---|
| OD-ID-01 | Public OTP never overwrites an existing patient's name | — |
| OD-ID-02 | Before sharing activation keep the sole granted record without renaming and flag mismatch/ambiguity; after activation use or reuse distinct provisional records by the documented matching ([IDENTITY §3](IDENTITY_AND_MIGRATION.md#3-public-booking-resolution-after-a-successful-booking-otp)) | **Dentist** approval of the clinical workflow before real use |
| OD-ID-03 | Compatibility policy for synthetic/local verification: exact reference + fresh OTP + valid time-bounded grant, shared-phone holders included; no public record or booking list, no clinical access. Not proof of adult identity | **Legal/privacy** approval mandatory before production activation of this policy (not obtained) |
| OD-ID-04, OD-ID-06 | Configurable **soft** alert threshold, default 5 simultaneously open provisional records per phone; reception owns the queue; above it records are still created or reused and one deduplicated alert is escalated; nothing public changes | Review process tested and staff trained before activation |
| OD-ID-07 | Narrow administrative name correction after in-person confirmation, with reason, expected version and append-only evidence; not verification | — |
| OD-ID-08 | Roll forward only after non-reversible identity changes: the PR #42 conditions plus permanent closure at the first name correction or formal verification ([runbook](ROLLBACK_RUNBOOK.md)) | — |
| OD-PAT-01 | `P-` + database sequence padded to at least 6 digits + one Damm check digit, immutable, never reused or truncated | — |
| OD-PAT-02 | Formal identity verification (verified status, date of birth, sex, method) **moved to EDHR-002C** | **Dentist and legal** review of sex values and requirements before 002C |
| OD-AUTH-09 | `patients.read`, `patients.channel.manage`, `patients.identity.verify` (correction, quarantine, review only), `appointments.subject.assign` for `doctor`, `receptionist`, `clinic_admin`; never `owner` alone | — |
| OD-ID-05 | The one-way activation mechanism exists, **off**, and unavailable in this release | 002C complete, queue and training, legal and dentist decisions, separate owner authorization, rollout verification |

**Owner technical approval (Issue #44 / #47, 2026-12-01, DEC-033)** for the **nonclinical** EDHR-002C directory on
synthetic data only. Not dentist, legal, clinical or production approval.

| Id | Owner-approved technical decision (implemented in Issue #47) | Still open (gate) |
|---|---|---|
| OD-PAT-03 (technical part) | Collect minimum name and at least one valid contact (phone or email), optional DOB where known (unknown stays unknown, precision `exact`/`estimated`), optional address and email. No invented DOB, age, sex or legal status; **no** national ID, occupation or sex field in this slice; phone-based booking contracts unchanged | **Legal/privacy** review of real data collection |
| OD-AUTH-05 | `patients.write`: `clinic_admin`, `receptionist`, `doctor`; `patients.archive`: `clinic_admin`, `doctor`; `patients.merge` (merge and reversal): `doctor` only. Reception may see duplicate candidates but not merge. `owner` alone has no patient data, archive or merge access | — |
| OD-LEG-02 (technical part) | Only non-authoritative family / dependent / emergency-contact / `guardian` **labels** on synthetic data; no legal-authority field, no age threshold, no consent and no access implied by any relationship; no DOB-based access decision | **Legal**: age of majority, guardian evidence and authority, mandatory guardian (see below) |

Still open:

| Id | Question | Recommendation and trade-off | Who | Blocks | Until decided |
|---|---|---|---|---|---|
| OD-ID-05 | When to activate shared-phone records | After the gates above | O, D, L | Activation | Off |
| OD-PAT-02 | Sex values and whether required; confirmation method | Split into OD-PAT-02a (sex) and OD-PAT-02b (in-person patient confirmation without identity documents). **Owner preferences recorded 2026-12-13 (DEC-034):** sex `male`/`female`, optional at registration, required to confirm; routine in-person confirmation, no documents. Dentist and counsel approval pending; see [VERIFICATION_AND_GUARDIANSHIP §8](VERIFICATION_AND_GUARDIANSHIP.md#8-decision-register) §8.0 and §8.6 | D, L | **002C-V** slice V-1 (Issue #49) and therefore 003 | No verification; the database refuses `verified` |
| OD-PAT-03 (legal part) | Legal/privacy review of the collected demographics for real data | Collect only what is used (data minimization) | L | Go-live | Synthetic data only |

## Authorization

Decided by the owner for EDHR-002A (Issue #39, DEC-030):

| Id | Decision |
|---|---|
| OD-AUTH-01 | Fixed code-defined roles and permissions per [ROLES_AND_PERMISSIONS](ROLES_AND_PERMISSIONS.md), amended by Issue #39. Union of explicit grants; no wildcard or inheritance; `owner` is not inherently clinical |
| OD-AUTH-02 | `clinic_admin` stays as the compatibility role; every existing account gets exactly it. Demographic permissions are reserved for later slices |
| OD-AUTH-04 | Owner-run offline CLI only for V1; no account HTTP API, default password or public registration |
| OD-AUTH-07 | Receptionist has neither `reports.read` nor `calendar.blocks.manage`. A doctor manages blocks only for the own actively linked active doctor; `clinic_admin` for all doctors; `owner` alone for none |
| OD-AUTH-05 | (Issue #44, DEC-033) Merge and reversal doctor only; reception flags or requests review; see [Identity and patients](#identity-and-patients) |

Still open (gated at the owning slice):

| Id | Question | Recommendation and trade-off | Who | Blocks | Until decided |
|---|---|---|---|---|---|
| OD-AUTH-03 | Doctor **clinical** read scope with several doctors | Clinic-wide now; decide before a second doctor. Care-relationship scope is safer, slows cover | O, D, L | 003 | One doctor only |
| OD-AUTH-06 | May another doctor amend a record? | Author only in V1; add attributed addendum later | D, L | 003 | Author only |
| OD-AUTH-08 | May reception record signed consents (without clinical content)? | Possibly for photography/guardian forms; start doctor-only | O, L | 005B | Doctor only |

## Clinical

| Id | Question | Recommendation | Who | Blocks | Until decided |
|---|---|---|---|---|---|
| OD-CL-01 | Periodontal conventions: sites, recession sign, mobility and furcation scales, bounds, attachment level | Record a named, versioned convention document | D | 004 (perio) | Perio disabled |
| OD-CL-02 | Surface codes, finding catalog, supernumerary teeth, chart orientation | As proposed in FR-ODO; supernumerary as note | D | 004 | — |
| OD-CL-03 | History categories, pregnancy relevance, review frequency | As proposed; no automatic reminders to review | D | 003 | — |
| OD-CL-04 | Minimum content to finalize an encounter | Complaint + one of exam, diagnosis, procedure, note | D | 003 | — |
| OD-CL-05 | Will staff reliably use in-progress/completed statuses (needed to finalize linked visits)? | Yes; confirm workflow. Alternative needs a different race-safety design | O, D | 003 | — |
| OD-CL-06 | Paper fallback and late entry rules | Allow with source and clinical date | D, L | 007 | — |

## Legal and professional

| Id | Question | Recommendation | Who | Blocks | Until decided |
|---|---|---|---|---|---|
| OD-LEG-01 | Answers to the [privacy and healthcare questions](SECURITY_AND_PRIVACY.md#9-egyptian-privacy-and-healthcare-questions-for-qualified-review) | Engage counsel before 003 ships to real use | O, L | Go-live | No real clinical data |
| OD-LEG-02 | Age of majority, guardian evidence and legal authority, mandatory guardian for minors | Counsel to define; no code default. Split into OD-LEG-02a…e in [VERIFICATION_AND_GUARDIANSHIP §8](VERIFICATION_AND_GUARDIANSHIP.md#8-decision-register) | L | 002C-V slice G-1 (Issue #49), 005B | Guardian is a label only, no age rule, no authority |
| OD-LEG-03 | Consent texts, kinds, signature method | Approved paper forms, signed and scanned; e-signature deferred | O, L | 005B production | Disabled |
| OD-LEG-04 | Prescription content, printing, signature, controlled drugs | Counsel + dentist approve layout and fields | D, L | 006B production | Disabled |
| OD-LEG-05 | Retention, deletion, patient access and copy requests | Keep everything until approved | O, L | Go-live | No clinical deletion |

## Security, storage, operations

| Id | Question | Recommendation and trade-off | Who | Blocks | Until decided |
|---|---|---|---|---|---|
| OD-SEC-01 | Multi-factor authentication for staff | **Require** before real clinical data (TOTP or passkey) | O | Go-live | Not live |
| OD-SEC-02 | Column-level encryption of selected clinical text | Not in V1; rely on disk encryption and access control | O, L | Go-live | None |
| OD-SEC-03 | Tamper-evident audit export | Periodic append-only external copy | O | Go-live | Database only |
| OD-SEC-04 | Patient record export (needed for access requests) | Design with counsel as a separate item | O, L | Go-live | No export |
| OD-SEC-05 | Backup frequency, RPO/RTO, off-site location | Daily full + point-in-time recovery; quarterly drill | O | Go-live | Not live |
| OD-SEC-06 | Audit review owner and alerting | Owner monthly review; alert on bulk access | O | Go-live | — |
| OD-SEC-07 | Purge rule for OTP challenges and proofs | Purge unreferenced rows after a short period | O, L | none | Kept |
| OD-SEC-08 | Idle timeout during clinical work (30 min today) | Keep; rely on draft saving | O | 003 | Keep |
| OD-ST-01 | Storage provider, region, key custody | Compare (a) managed object storage with managed keys: durable, cost and transfer questions; (b) on-premises disk: local, but backup and key discipline fall on the clinic. Recommend (a) if counsel permits the region. **No choice or spend made** | O, L | 005A production | Local dev adapter only |
| OD-ST-02 | File size, per-patient quota, allowed types | Decide from real equipment output | O, D | 005A | Uploads disabled |
| OD-ST-03 | CBCT volumes and viewer | Defer viewer and bulk upload; keep originals | O, D | later | Not supported |
| OD-ST-04 | Malware scanner | Self-hosted engine behind the abstraction (no files leave the system) | O | 005A production | Uploads disabled |
| OD-RX-01 | PDF library, Arabic font, licences | Evaluate for correct shaping and licence terms; self-hosted font | O | 006B | No PDF |
| OD-NOT-01 | Follow-up reminder provider, content, timing, opt-in | After the booking messaging provider; no clinical content | O, L | FU-02 | No reminders |
| OD-IMP-01 | Legacy sources, columns, who reconciles | Collect a **synthetic** sample layout first | O | 006C | No import |

## EDHR-002C-V (in-person patient confirmation and guardian authority; HOLD)

The register is in [VERIFICATION_AND_GUARDIANSHIP §8](VERIFICATION_AND_GUARDIANSHIP.md#8-decision-register) (status in §8.0, the consolidated
professional questions in §8.6, the decisions that will block EDHR-003 in §8.5). Tracking: Issue #49 (HOLD).

**Approved by the owner on 2026-12-13 (DEC-034):** technical OD-VER-T1…T6 (T7 kept as a required safeguard); operational
OD-VER-01 (only `doctor` and `clinic_admin` confirm, correct, reject and revoke), OD-VER-02 (activation needs its own
authorization; none given), OD-VER-06 (mismatch opens a review case), OD-VER-07 (quarantine not lifted in this
milestone).

**Owner business preferences, not professional approvals:** OD-PAT-02a (sex), OD-PAT-02b (in-person confirmation
without identity documents), OD-VER-03 (exact DOB to confirm). These three still need dentist and counsel approval and
**block slice V-1**.

**Still pending, not blocking V-1:** OD-VER-04 (counsel check; default no document data), OD-VER-05 (default refuse
conflicting merges), OD-VER-08, OD-GRD-*, OD-LEG-01, OD-LEG-02a…e, OD-SCOPE-01.
EDHR-003 stays blocked until all four 002C-V slices are approved and complete (DEC-033); only an explicit owner decision
(OD-SCOPE-01) could change that.

## Recommended first decisions

Dentist and counsel answers to OD-PAT-02a, OD-PAT-02b and OD-VER-03 (slice V-1; the owner's decisions are recorded), then OD-LEG-02b/d/e, OD-GRD-01, OD-GRD-M1 and
OD-GRD-T1/T3 (guardian authority, slice G-1), then OD-CL-04/05 and OD-AUTH-03/06; start OD-LEG-01 and OD-ST-01 early because of
lead time.

### Before phone sharing can be switched on (none of this is satisfied)

EDHR-002C complete; the threshold and review process tested and staff trained; legal/privacy approval of OD-ID-03;
dentist approval of the clinical workflow of OD-ID-02; separate explicit owner authorization (OD-ID-05); a rollout
verification plan; and a later release that opens the activation gate.
