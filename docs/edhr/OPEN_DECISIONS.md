# EDHR open decisions

Nothing here is decided unless marked as decided (Authorization). Each open row has a recommendation and the behaviour while undecided. "Blocks" is the first backlog
item that cannot finish without an answer. Deciders: **O** owner, **D** dentist, **L** qualified legal reviewer.

## Owner-approved already (Issue #37), not reopened

EDHR scope expansion as a goal; documentation-only EDHR-001; dentist-authored records; Arabic-first; modular monolith;
no automated diagnosis or dosing; no public clinical portal; no billing; `clinic_admin` gains no automatic clinical
privilege; receptionist excluded from diagnoses, images, medical history and prescriptions; no real import, paid
provider, deployment or auto-merge; synthetic data only.

## Identity and patients

| Id | Question | Recommendation and trade-off | Who | Blocks | Until decided |
|---|---|---|---|---|---|
| OD-ID-01 | Stop public OTP from renaming existing records? | **Yes.** Protects records; reception must fix real typos | O | 002B | Current behaviour; no clinical data |
| OD-ID-02 | Different name on a known phone: new provisional record or attach and flag? | **Provisional** after activation (avoids clinical mixing; costs review work). Alternative: always attach and flag (fewer duplicates, higher misattribution) | O, D | 002B | Attach and flag (pre-activation) |
| OD-ID-03 | May a shared-phone holder manage any booking of that phone by reference (adults too)? | Keep (same as today): fresh OTP, the exact reference and a valid grant, acknowledged as **not** independent proof of an adult's identity (Issue #41); revisit if patients ask for separation | O, L | 002B | Keep |
| OD-ID-04 | Limit on open provisional records per phone and review ownership | Set a configurable cap after measuring; reception owns the queue. Issue #41 proposes 5 as a starting value (an architect proposal, not measured) | O | 002B activation | No activation |
| OD-ID-05 | When to activate shared-phone records | After the review queue and staff training; soon after 002C | O | 002C | Off |
| OD-ID-06 | What happens to a public booking when the phone is at the cap? | **Soft cap:** keep creating a provisional record and escalate the review queue. The OTP response must not differ and a booking proof must name a record, so a hard cap means attaching to an existing record (mixes people) or issuing a proof that cannot book (visible at booking). Trade-off: only the rate limits bound abuse | O | 002B activation | No activation |
| OD-ID-07 | How does staff correct a wrong name once public renaming stops and before 002C profile editing? | Audited name correction with a reason inside the 002B verification action. Alternative: no correction until 002C | O | 002B | Not started |
| OD-ID-08 | When does the [application-rollback window](IDENTITY_AND_MIGRATION.md#application-rollback-proposed-issue-41) close? | Also close it at the first staff verification or name correction, because rolled-back code renames again (against OD-ID-01). Trade-off: the window may close on the first working day. Alternatives: accept renaming during a rollback; or refuse second-phone grants and keep-old-grant until the owner closes the window | O | 002B | No production migration |
| OD-PAT-01 | Record number format | `P-` + sequence (6+ digits) + check digit; sequential numbers reveal patient volume to staff. Proposed detail: one Damm check digit as the last character, no second separator (Damm catches every single-digit error and adjacent swap; Luhn misses 09/90); pin the table with test vectors | O | 002B | — |
| OD-PAT-02 | Sex/gender values and whether required | `female`, `male`, `unspecified`; required to verify. Verification (FR-IDN-05) is in 002B, so decide before 002B or move verification to 002C | D, L | 002B verification, 002C | — |
| OD-PAT-03 | Which optional demographics to collect (address, email, occupation; national ID is **not** proposed) | Collect only what is used (data minimization) | O, L | 002C | Optional, empty |

## Authorization

Decided by the owner for EDHR-002A (Issue #39, DEC-030):

| Id | Decision |
|---|---|
| OD-AUTH-01 | Fixed code-defined roles and permissions per [ROLES_AND_PERMISSIONS](ROLES_AND_PERMISSIONS.md), amended by Issue #39. Union of explicit grants; no wildcard or inheritance; `owner` is not inherently clinical |
| OD-AUTH-02 | `clinic_admin` stays as the compatibility role; every existing account gets exactly it. Demographic permissions are reserved for later slices |
| OD-AUTH-04 | Owner-run offline CLI only for V1; no account HTTP API, default password or public registration |
| OD-AUTH-07 | Receptionist has neither `reports.read` nor `calendar.blocks.manage`. A doctor manages blocks only for the own actively linked active doctor; `clinic_admin` for all doctors; `owner` alone for none |

Still open (gated at the owning slice):

| Id | Question | Recommendation and trade-off | Who | Blocks | Until decided |
|---|---|---|---|---|---|
| OD-AUTH-03 | Doctor **clinical** read scope with several doctors | Clinic-wide now; decide before a second doctor. Care-relationship scope is safer, slows cover | O, D, L | 003 | One doctor only |
| OD-AUTH-05 | Who may merge | Doctor only; reception requests. Slower but safer | O | 002C | No merge |
| OD-AUTH-06 | May another doctor amend a record? | Author only in V1; add attributed addendum later | D, L | 003 | Author only |
| OD-AUTH-08 | May reception record signed consents (without clinical content)? | Possibly for photography/guardian forms; start doctor-only | O, L | 005B | Doctor only |
| OD-AUTH-09 | Which reserved permissions does 002B grant, and which one lists a phone's records (name, record number) in staff booking? | Approve `patients.channel.manage`, `patients.identity.verify` and `appointments.subject.assign` as in [ROLES §7](ROLES_AND_PERMISSIONS.md#7-reserved-permissions-proposed-not-implemented-not-approved); also grant `patients.read` to the same roles, used in 002B only for that lookup | O | 002B | Reserved, not granted |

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
| OD-LEG-02 | Age of majority, guardian evidence, mandatory guardian for minors | Counsel to define; no code default | L | 002C | Guardian optional, no age rule |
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

## Recommended first decisions

The 002B set below, then OD-CL-04/05 and OD-AUTH-03/06, and start
OD-LEG-01 and OD-ST-01 early because of lead time.

### EDHR-002B activation (Issue #41, on hold; nothing below is approved)

- **Before implementation:** OD-ID-01, OD-ID-02, OD-ID-03, OD-ID-04, OD-ID-06, OD-ID-07, OD-ID-08, OD-PAT-01,
  OD-AUTH-09, and OD-PAT-02 (or an owner decision to move identity verification to 002C).
- **Before phone sharing is switched on:** the approved cap and review process tested, then OD-ID-05. A changed
  shared-phone policy is not activated in production without the legal review of OD-ID-03.
