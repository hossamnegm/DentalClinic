# EDHR-002B migration, rollback and owner commands (runbook)

Scope: synthetic and local verification. **No production migration, activation or deployment is approved** (Issue #41).
Nothing here runs automatically. Commands read the configured database; they print counts and codes only.

```
dotnet run --project src/backend/DentalClinic.Api -- patients identity-report
dotnet run --project src/backend/DentalClinic.Api -- patients open-review-cases [--apply --actor <username>]
dotnet run --project src/backend/DentalClinic.Api -- patients phone-sharing
dotnet run --project src/backend/DentalClinic.Api -- patients rollback-check
```

Exit codes: 0 done or conditions met, 1 usage, 2 refused or a condition failed, 3 database unavailable.

## 1. Migrate (needs separate owner authorization for any real environment)

1. `patients identity-report` (works before the migrations). The signals prioritise review; they do not prove that a
   record mixes people.
2. Stop the application. Take a backup, restore it to a separate database and verify the restore (row counts of
   `patients.*` and `booking.*`). Rehearse steps 3–5 on that copy.
3. Apply the migrations (see `src/backend/README.md`): Patients `PatientIdentityFoundation`, Booking
   `AppointmentSubjects`, and for 002C Patients `PatientDirectoryFoundation` (needs `pg_trgm`). Deploy the matching build. Old and new application versions never run together.
4. `patients open-review-cases` (preview), then `--apply --actor <staff with patients.identity.verify>`.
5. Run the regression matrix (IDENTITY_AND_MIGRATION §9).

What the migration does: every existing record keeps id, name, phone and timestamps; gets a record number in
`(created_at_utc, id)` order; stays `unverified`; gets one contact and one `legacy_backfill` grant dated at its
creation. Existing management proofs become `legacy`: limited to the patient they recorded, and one that recorded
none never gains access. No appointment, proof, idempotency or outbox row is changed.

## 2. Application rollback (schema kept)

The only permitted target is a build **with EDHR-002A enforcement and without EDHR-002B** (`53465c9` or later, before
this change). A pre-002A build is never a target.

1. Stop the application and keep it stopped.
2. Take and verify a backup.
3. `patients rollback-check`. Every line must be `OK`:

| Code | Condition |
|---|---|
| `phone_sharing_not_activated` | Activation marker absent |
| `no_irreversible_identity_write` | No name correction or in-person patient confirmation (`first_formal_verification` marker), ever (durable marker; cannot be reset) |
| `every_record_anchored` | No `NULL` phone anchor |
| `one_grant_matching_anchor` | Each record: exactly one active grant, for its anchor |
| `contact_matches_anchor` | Each record's only active contact is its anchor |
| `no_quarantined_or_provisional_record` | The older build ignores identity status |
| `every_proof_expired` | No unexpired verification or management proof, including pre-existing ones (the older build checks no grant). Wait and run again |
| `no_directory_write` (002C) | No registration key, revision, relationship, merge or non-`active` record (an older build ignores record status and merges) |

**After EDHR-002C (Issue #47):** a rollback from a 002C build to a 002B build uses the same check; the 002C schema
stays (older builds ignore it). Once any directory write exists, roll forward only.

4. Any `FAIL` other than `every_proof_expired`: **roll forward only.** There is no bypass and no repair script; do not
   edit rows to make a check pass.
5. The check cannot see that the application is stopped, that the backup restores, or which build is deployed: confirm
   these yourself.
6. While rolled back: public verification renames records again, identity status and visit subjects are ignored, and
   clinical work must not exist. Records the old build inserts get a number, contact and grant from the compatibility
   trigger. Deploy forward again as soon as possible.

After the first name correction the database itself refuses a rename without revision evidence, so an old build could
not rename records even if it were started by mistake.

## 3. Schema `Down` (different from application rollback)

`Down` of `PatientIdentityFoundation` succeeds only while the data is exactly the backfill (no new record, grant,
contact change, case, revision, change row, marker or new-build proof). `Down` of `AppointmentSubjects` succeeds only
with no subject row. `Down` of `PatientDirectoryFoundation` (002C) succeeds only with no revision, relationship,
merge, registration key, non-`active` record, date of birth, email, address or moved canonical pointer; it keeps
`pg_trgm`. Otherwise it refuses and changes nothing. Never delete data or disable triggers to force it:
restore the verified backup (with the loss that implies, an owner decision) or roll forward.

## 4. Phone-sharing activation: unavailable

`patients phone-sharing` previews counts. Apply is refused in this release: the only activation gate is closed in code
(no configuration, endpoint or flag opens it) and the database accepts the marker only in databases named
`dc_test_…` / `dc_synthetic_…`. A later release needs all of: EDHR-002C complete (including its gated verification
work), review queue and staff training,
approved legal/privacy and dentist decisions, separate explicit owner authorization and a rollout verification plan.
A database administrator can still alter triggers: restrict that access.

## 5. Notifications and in-flight limits

The outbox stores no phone. The recipient is the record's current primary contact, resolved at dispatch. With no
contact the message returns to `pending` for `Booking:Outbox:NoRecipientDeferSeconds` (default 900) without consuming
an attempt, and is never marked sent. **Not guaranteed:** if a number is changed after the sender resolved it and
before the provider delivered, that one message can reach the old number; delivery is at-least-once.
