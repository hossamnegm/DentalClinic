# Roles and permissions (proposed)

Requirements: [FR-AUTH-01…04](REQUIREMENTS.md#2-authorization-and-audit). The three roles requested by Issue #37
(Owner, Doctor, Receptionist) are owner-approved goals; the exact matrix, the treatment of `clinic_admin` and the
clinical scope are proposals ([OPEN_DECISIONS](OPEN_DECISIONS.md), OD-AUTH-*).

## 1. Today

One role, `clinic_admin` (database CHECK), required by one authorization policy on the whole `/api/admin` group and by
the session validator. It sees appointments with patient names and phones, and configures the clinic. No doctor or
receptionist account exists, and no account is linked to a doctor (DEC-018, DEC-020).

## 2. Roles

| Role | Intent | Clinical access |
|---|---|---|
| `clinic_admin` (existing) | Compatibility role: exactly today's capabilities, plus patient demographics (proposal) | **None** |
| `owner` | Configuration, account management, audit | **None inherent** |
| `receptionist` | Demographics and appointments | **None** |
| `doctor` | Authorized clinical read, write, finalize | Yes, with an active doctor link |

An account may hold several approved roles (for example the owner who is also the doctor holds `owner` and `doctor`).
Permissions are the union. There is no role inheritance and no wildcard.

## 3. Permission matrix

✔ granted · — denied

| Permission | clinic_admin | owner | receptionist | doctor |
|---|:-:|:-:|:-:|:-:|
| `appointments.read` | ✔ | — | ✔ | ✔ |
| `appointments.manage` (book, reschedule, cancel, check-in, no-show) | ✔ | — | ✔ | — |
| `appointments.progress` (start, complete) | ✔ | — | ✔ | ✔ |
| `appointments.subject.assign` | ✔ | — | ✔ | ✔ |
| `calendar.blocks.manage` | ✔ | — | — (OD-AUTH-07) | — |
| `clinic.configure` (doctors, services, hours) | ✔ | ✔ | — | — |
| `booking.configure` (booking settings) | ✔ | ✔ | — | — |
| `reports.read` | ✔ | ✔ | — (OD-AUTH-07) | — |
| `patients.read` / `patients.write` | ✔ | — | ✔ | ✔ |
| `patients.archive` | ✔ | — | — | ✔ |
| `patients.identity.verify` (includes quarantine and reconciliation) | ✔ | — | ✔ | ✔ |
| `patients.channel.manage` (grant, revoke, phone change) | ✔ | — | ✔ | ✔ |
| `patients.merge` | — | — | — | ✔ |
| `followups.manage` (due date and label only) | ✔ | — | ✔ | ✔ |
| `clinical.read` | — | — | — | ✔ |
| `clinical.write` | — | — | — | ✔ |
| `clinical.finalize` / `clinical.amend` | — | — | — | ✔ |
| `clinical.attachments.read` / `.write` | — | — | — | ✔ |
| `clinical.prescribe` | — | — | — | ✔ |
| `clinical.print` (clinical documents, consent summary) | — | — | — | ✔ |
| `consent.record` | — | — | — (OD-AUTH-08) | ✔ |
| `consent.templates.manage` | — | ✔ | — | ✔ |
| `import.run` | — | ✔ | — | — |
| `accounts.manage` | — | ✔ | — | — |
| `audit.read` | — | ✔ | — | — |
| `clinical.export` | — | — | — | — (not offered until OD-SEC-04) |

Notes:

- Mapping to today's routes: the single appointment status route (`…/appointments/{reference}/status`) declares
  `appointments.progress`, and its handler additionally requires `appointments.manage` for `checked_in` and `no_show`;
  `allowedActions` reflects the caller. Reading calendar blocks needs `appointments.read`; creating or releasing them
  needs `calendar.blocks.manage`. Staff booking, reschedule options and immediate slots need `appointments.manage`.
- "Owner is not inherently clinical": `owner` reads audit metadata (ids, actions, times) but no clinical content. The
  audit viewer shows record numbers only if the account also holds `patients.read`.
- Import also needs `patients.write` for patient rows (duplicate candidates are identity data) and `clinical.write`
  for clinical rows, so an `owner`-only account can validate files but sees no candidate details and applies nothing.
- Receptionists never receive diagnoses, images, medical history, alerts, prescriptions, consents' content, plan items
  or follow-up clinical reasons — not as data, counts, badges or error details. Free-text appointment reasons they can
  see must not be used for clinical content.

## 4. Object-level rules (checked on the server for every request)

| Rule | Applies to |
|---|---|
| The object belongs to the patient cluster in the route | every clinical object, attachment, link |
| Writes require the account's active doctor link; author = that doctor | all clinical writes |
| Draft edit/discard/finalize: authoring doctor | encounters, plans, prescriptions |
| Amendment: authoring doctor (OD-AUTH-06) | encounters, history revisions of others are new revisions, never edits |
| Appointment doctor = linked doctor for linkage | encounters |
| Download/preview: permission + status `available` + patient scope | attachments, documents |
| Out of scope or unknown id → `404`; missing permission → `403` before lookup | all |

Clinic-wide read for linked doctors is proposed for the one-doctor clinic (OD-AUTH-03). It must be re-decided before a
second doctor is onboarded; the check lives in one policy component so it can be narrowed to a care relationship.

**Break-glass is not proposed.** No emergency override exists unless the owner approves a written policy (who, when,
reason, alerting, review).

## 5. Provisioning, migration and revocation

Owner-run CLI (names indicative):

```
admin grant-role   --username <u> --role <role>
admin revoke-role  --username <u> --role <role>
admin link-doctor  --username <u> --doctor <doctorId>
admin unlink-doctor --username <u>
admin show-access  --username <u>
```

- Each mutating command previews the effective permission change, needs confirmation, is idempotent and writes a
  security audit event.
- Migration gives every existing account `clinic_admin` and nothing else. **No account becomes clinical by
  migration.**
- Any role or link change, disable or password reset rotates the security stamp: sessions end on the next request.
- `clinic provision --actor` keeps requiring an active account with `clinic.configure`.
- The first clinical account is created deliberately: `grant-role doctor` then `link-doctor`.

## 6. Backend enforcement design

1. Session validator: account active, stamp unchanged and **at least one active role** (replaces the `clinic_admin`
   equality check). Roles are loaded from the database on every request; cookie claims are not trusted for decisions.
2. Host group `/api/admin`: authenticated staff + a rule that every endpoint declares exactly one permission.
3. A test enumerates all routes against an expected route → permission table; startup fails on an unmapped route.
4. A matrix test calls every route as each single role and asserts 403/allowed exactly as above.
5. Existing public routes and OTP flows are unaffected; patient proofs never authenticate staff.

EDHR-002A ships this alone, with existing accounts behaving identically, before any new role is granted.

## 7. Frontend behaviour

- `GET /api/admin/auth/me` adds `permissions` (additive; `roles` kept).
- Routes declare a required permission; a guard shows a "no permission" page (no data requested). Navigation hides
  unavailable sections.
- Components never request clinical data without the permission; a 403 clears any shown content.
- The dashboard and calendar hide sections the account cannot read (e.g. the report summary without `reports.read`).
- Session end clears all in-memory clinical state (the one exception is unsaved draft text, UX workflow rule in
  [CLINICAL_WORKFLOWS §8](CLINICAL_WORKFLOWS.md#8-interruptions-and-conflicts)). The UI is a convenience; the server
  decides.
