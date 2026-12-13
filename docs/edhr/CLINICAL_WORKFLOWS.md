# Clinical workflows (proposed)

Clinical conventions marked `[CL]` need dentist approval. The system records what clinicians decide; it does not
diagnose, recommend, select drugs or calculate doses.

## 1. Reception: before the visit

1. Search by name, phone or record number; or register (duplicate check, explicit decision).
2. Book through the existing staff booking flow with the **selected** record; or the patient books online (no change
   for the patient).
3. At check-in: confirm who the visit is for; set the appointment subject if it differs; for `unverified`/`provisional`
   records a doctor or clinic_admin confirms the patient's details in person (name, exact DOB, sex; no identity
   document, 002C-V, not built); work any review case shown. Check-in itself never confirms a patient.
4. Record check-in (existing status). No clinical screen is available to reception.

## 2. Doctor: the visit

1. Open the patient from the appointment details. The screen shows record number, name, age, and **active alerts**.
2. Review medical history; add or revise items; record "reviewed".
3. Move the appointment to in progress (existing status), create or open the draft encounter linked to it, attesting
   the patient match if no subject was recorded.
4. Record complaint, history, examination, optional vitals; chart findings; periodontal exam if done; diagnoses;
   performed procedures (optionally against plan items); outcomes, instructions, follow-up.
5. Attach images or documents; create or update the treatment plan; draft a prescription if enabled.
6. Review alerts again and **finalize**. Complete the appointment (separate action, either order once in progress).

## 3. State machines

### Encounter

```mermaid
stateDiagram-v2
  [*] --> draft: create
  draft --> draft: save
  draft --> discarded: discard (reason)
  draft --> finalized: finalize
  finalized --> finalized: amendment finalized (new version, reason)
  finalized --> entered_in_error: voiding amendment
```

An amendment draft lives beside the finalized version; readers keep seeing the last final version, with an "amendment
in progress" notice. Versions are never edited after finalization. A discarded draft is kept and audited.

### Appointment and encounter are independent

| Appointment status | Draft linked | Finalize linked | Note |
|---|:-:|:-:|---|
| confirmed | no | no | Check in first |
| checked_in | yes | no | May still be cancelled; then unlink or discard the draft |
| in_progress | yes | yes | Cannot be cancelled or marked no-show |
| completed | yes | yes | Documentation after the visit is normal |
| cancelled / no_show | no | no | Use a standalone encounter if something clinical happened |

Appointment completion never finalizes an encounter. A worklist shows completed appointments without a finalized
encounter and old drafts; nothing is automatic. If the clinic does not use the in-progress/completed statuses,
linked encounters cannot be finalized: using those statuses becomes part of the workflow (OD-CL-05).

### Treatment plan item

```mermaid
stateDiagram-v2
  [*] --> proposed: version proposed
  proposed --> accepted
  proposed --> rejected: reason
  accepted --> in_progress: first finalized procedure referencing it
  accepted --> cancelled: reason
  accepted --> proposed: withdrawn decision or changed item
  in_progress --> completed: clinician marks complete
  in_progress --> cancelled: reason
  rejected --> proposed: new version
```

A procedure recorded against a not-yet-accepted item is stored and flagged; acceptance is never inferred.

### Prescription

```mermaid
stateDiagram-v2
  [*] --> draft
  draft --> issued: issue (snapshot)
  draft --> [*]: discard
  issued --> cancelled: reason
  issued --> replaced: replacement issued
```

### Consent, follow-up, attachment

- Consent: `recorded → withdrawn | superseded` (events; evidence kept).
- Follow-up: `open → scheduled → completed`; `open → dismissed`; a cancelled or no-show linked appointment returns it
  to `open` (derived on read from the appointment status).
- Attachment lifecycle: [ARCHITECTURE §7](ARCHITECTURE.md#7-attachment-storage).

## 4. Medical history

Categories and presence rules: FR-MH-01/02. Display order proposal `[CL]`: alerts → allergies → current medication →
conditions → pregnancy → surgery/hospitalization → smoking → family → dental → notes. "Not recorded", "unknown",
"absent" and "present" are visually distinct. Pregnancy shows its as-of date; the system never assumes it still
applies or no longer applies.

## 5. Odontogram

- Dentition view: permanent, primary or mixed; the choice is a display setting, the data is per tooth.
- Three layers with distinct styles and a text legend: observed findings, planned items, completed procedures.
- Select tooth → surfaces → finding. Several findings per tooth. History panel by encounter.
- A bridge is one group over several teeth with abutment/pontic roles.
- `missing` and `extracted` are recorded observations; recording an extraction procedure does not by itself change
  the chart (the UI prompts the clinician to record the observation).

## 6. Periodontal examination

Sites per tooth MB, B, DB, ML, L, DL; entry order configurable only after approval. Pending dentist decisions
(OD-CL-01): recession sign, mobility scale, furcation grading and sites, bounds, whether attachment level is shown.
Comparison shows two dated exams side by side; no automated classification.

## 7. Amendment and correction

| Situation | Action |
|---|---|
| Error in a finalized encounter | Amendment with reason; original visible |
| Encounter recorded on the wrong patient | Voiding amendment (`entered_in_error`) on the wrong record; new encounter on the right one; wrong-record entries are shown as voided with reason; follow the privacy incident procedure if disclosed |
| Wrong history item | New revision `entered_in_error` |
| Wrong attachment link or patient | End the link / mark entered in error; re-upload to the right patient |
| Wrong prescription | Cancel with reason, issue replacement |
| Duplicate records | Merge (FR-PAT-09) |

## 8. Interruptions and conflicts

- Drafts save to the server; leaving with unsaved changes warns.
- Session expiry: today the app navigates to the login page. The proposal for clinical editors is autosave to the
  server at short intervals, plus keeping only the unsaved text of the open draft in memory (screen hidden) until the
  **same** account signs in again; any other account or a reload discards it. Nothing is written to browser storage.
  If review prefers clearing everything at session end, autosave alone limits the loss.
- Stale version: show the server version, keep the user's text visible for copying, require reload before saving.
- Audit, storage or database unavailable: show unavailable; never show partial history as complete.

## 9. Downtime and printing

Printed or downloaded material is a copy at that time and carries the record number, date and version. A paper
fallback during downtime is entered later with source and clinical date recorded (OD-CL-06).
