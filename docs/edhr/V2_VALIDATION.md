# V-2 confirmation UI — implementation and validation (2026-12-28)

Status: **NEEDS VERIFICATION / Draft review**. Refs Issue #49 and DEC-035.
Starting main: `c0334bc0adca8a95c6d34cc84f74a8ef2f661b50` (merged #53 and #54).

## Delivered scope

- Profile confirmation panel with the approved Arabic labels, confirmation/correction/revocation/mismatch dialogs,
  paged evidence history, and the date and staff id of the last confirmation.
- Confirmation uses read-only stored values, an exact DOB, recorded sex and an explicit presence checkbox. Missing
  or estimated details lead to the ordinary demographics edit before confirmation.
- Confirmed correction requires a reason and renewed presence. Revocation requires a reason and remains available
  for an archived confirmed record. Mismatch reporting uses the existing rejection API and review queue.
- Actions follow `patients.identity.attest`; reception sees status without confirmation actions and owner alone has
  no panel. Legacy name correction and quarantine controls also respect the extra permission on confirmed records.
- Optional sex selectors at registration and demographics edit; no default or inference. Removing sex from an
  unconfirmed record sends the explicit `clearSex` flag. Confirmed DOB/sex stay locked in ordinary edits while
  email/address editing remains available.
- Merge comparison shows each side's status and sex and explains that merge does not transfer confirmation.
- Writes bind the loaded version and an in-memory idempotency key. An unchanged explicit retry after an uncertain
  response reuses the key. A stale record requires reload and fresh review. Forms/evidence are discarded on record
  changes and access loss; private values are kept out of URLs and browser storage.

Backend API, database schema/migrations, roles and activation logic are unchanged. The existing profile fields
`sex` and `patientConfirmationEnabled` supply UI state; a missing/false gate fails closed.

## Checks actually observed

| Check | Result |
|---|---|
| Original frontend suite on starting main | 244/244 passed |
| Final frontend suite | **272/272 passed**, 26 files, exit 0 |
| Production Angular build | Passed; 5 static routes prerendered |
| Static prerender checks | Passed: 5 public pages and CSR fallback |
| Existing token contrast checks | Passed: all 22 pairs meet the checker thresholds |
| Backend solution build | Passed, 0 warnings and 0 errors |
| Backend tests through the built test assembly | **164 passed, 666 skipped, 0 failed/errors**; total 830 |
| Real-PostgreSQL confirmation, migration, concurrency and backup/restore tests | **Not verified**: included in the 666 skips; test PostgreSQL was unavailable |
| Real-browser journeys, keyboard/modal behavior, 320 px rendering | **Not verified**: browser could not connect to the local fixture |

Frontend checks used the repository's `npm run test:ci -- --no-progress`, production build, `check:prerender` and
`check:contrast` scripts. The new coverage adds 28 cases to the original 244, including permission boundaries,
gate-off/missing fields, dedicated write routes, required presence/reasons, idempotent retries, stale-version focus
and reload, pagination, late responses, logout cleanup, optional/cleared sex and merge comparison.

The unit-test DOM does not implement native `dialog.showModal`/`close`; this spec supplies a fixture-local shim.
Its passing focus/state tests do **not** establish native focus trapping or Escape behavior in a real browser.

The normal `dotnet test --solution ... --no-build --no-restore` invocation could not establish its test-platform
named-pipe connection in this environment and ran zero tests. After a successful build, invoking
`dotnet tests/backend/DentalClinic.Api.Tests/bin/Debug/net10.0/DentalClinic.Api.Tests.dll` directly produced the
830-test summary above. `DENTALCLINIC_TEST_POSTGRES` was unset; all database-dependent skips were explicit.
Docker startup was unavailable, and browser navigation to a temporary synthetic local fixture timed out. No browser
journey or direct-API authorization result from that fixture is counted as passed.

## Outstanding acceptance evidence

AC-VE2E-01 remains **pending**. Before treating V-2 as accepted:

1. Run the full backend suite with the existing PostgreSQL test setup, including the #54 regression and M4/M4b
   backup/restore checks; keep the result separate from the unit-only summary above.
2. Exercise real application journeys as doctor and clinic_admin: confirm, correct, revoke and record a mismatch;
   verify evidence, review cases and updated profile state.
3. Verify receptionist status-only UI, owner exclusion and direct-route/API denials, using valid sessions/CSRF for
   negative API checks.
4. Check gate-off and incomplete/estimated DOB cases, stale versions, keyboard-only completion, native dialog focus
   and Escape, error announcements, RTL and 320 px overflow, and private-data cleanup after logout.

Use disposable synthetic testing under the existing test workflow. The persistent confirmation gate remains off.
Issue #49 stays open for review, pending acceptance and G-1/G-2. Guardian authority, clinical records, real data,
messaging, shared-phone activation, QR and production deployment are outside this change.
