# Clinic profile: Ahmed Hashem Dental Clinic

This document is the **single canonical source** for the clinic's approved information (Issue #28, MVP-013, DEC-025).
- **Bookable part** (doctor, services, hours): provisioned into the Clinic database by the owner-run `clinic provision`
  command. That command's code manifest
  (`src/backend/Modules/Clinic/Features/Provisioning/ApprovedClinicProfile.cs`) must stay identical to the "Bookable
  catalog" section below, and a test enforces this.
- **Identity and contact** (section 1) and the weekly hours: shown on the public website since Public Website Completion
  (MVP-016, DEC-028) as build-time configuration (`src/web/src/app/core/brand/brand.config.ts` and `index.html`). A web
  test (`clinic-profile.spec.ts`) keeps them identical to this document. Change this document first, then the web
  configuration, then rebuild and redeploy. The public site lists services only from the public API, never from this
  document.

Status legend:
- **Approved**: confirmed by the owner, use as written.
- **Awaiting content approval**: do not publish or invent it.
- **Deferred**: an owner or vendor decision for a later phase.

## 1. Identity and contact

Approved and shown on the public site (MVP-016). No Clinic database columns exist for these on purpose.

| Field | Value | Status |
|---|---|---|
| Clinic name (Arabic) | عيادة د/ أحمد هاشم للأسنان | Approved |
| Clinic name (English) | Ahmed Hashem Dental Clinic | Approved |
| Doctor (booking catalog) | د. أحمد هاشم: one active doctor initially; the schema supports more | Approved |
| Education | حاصل على بكالوريوس طب وجراحة الفم والأسنان من جامعة طنطا | Approved |
| Professional claims | None. No specialist, consultant, professor, board or years-of-experience claims | Approved (as a restriction) |
| Booking and inquiries phone | 01016033698 (`+201016033698`) | Approved |
| Emergencies and contact phone | 01025937307 (`+201025937307`). Do **not** claim a 24-hour emergency service | Approved |
| Address | مدخل فيشا الكبرى، الشارع الكبير، بجوار البريد، فوق محل سفنكس، مركز منوف، محافظة المنوفية، مصر | Approved |
| Map | https://maps.app.goo.gl/Dkr94qJhJzeNHVop9 | Approved |
| Prices on the public site | Hidden | Approved |

## 2. Bookable catalog (provisioned into the Clinic database)

**Doctor:** د. أحمد هاشم, active. Provisioning key `doctor.ahmed-hashem`. Status: Approved.

**Services:** exactly eight, all active, all offered by the doctor above. Status: Approved.
- Every price is SQL `NULL`, never 0, and has no currency. A future admin may set prices; the public API never shows
  price or buffer.
- The booked occupancy is the clinical duration plus the 10-minute buffer after the session.

| # | Arabic service name | Clinical duration (min) | Buffer after (min) | Stored price | Provisioning key |
|---|---|---:|---:|---|---|
| 1 | كشف واستشارة أسنان | 30 | 10 | NULL | `service.consultation` |
| 2 | تنظيف الأسنان وإزالة الجير | 45 | 10 | NULL | `service.cleaning-scaling` |
| 3 | حشوات الأسنان التجميلية والعلاجية | 60 | 10 | NULL | `service.fillings` |
| 4 | علاج العصب (حشو الجذور) | 90 | 10 | NULL | `service.root-canal` |
| 5 | خلع الأسنان البسيط | 45 | 10 | NULL | `service.simple-extraction` |
| 6 | تبييض الأسنان | 60 | 10 | NULL | `service.whitening` |
| 7 | استشارة التركيبات الثابتة والمتحركة | 30 | 10 | NULL | `service.prosthodontic-consultation` |
| 8 | متابعة بعد العلاج | 15 | 10 | NULL | `service.follow-up` |

**Weekly hours:** Sunday to Thursday, 16:00–22:00 clinic-local time. Friday and Saturday are closed. Status: Approved.
- Storage: five `clinic.doctor_working_hours` rows, weekdays 0–4 (`0 = Sunday … 6 = Saturday`).
- There is **no recurring fixed break**. For an ad-hoc break, staff add a manual calendar block (MVP-008) or a closure.

**Booking policy:** `Africa/Cairo / 15 / 60 / 30`. Status: Approved, MVP-012 (DEC-024).
- Values: time zone (read-only), start grid in minutes, patient minimum notice in minutes, horizon in days.
- It is stored in `booking.booking_policy` and edited only at `/admin/booking-settings`.
- Provisioning **reads and validates** it. It never seeds or overwrites it, and there are no separate clinic-level
  settings.

### Slot fit (15-minute grid, window 16:00–22:00)
A start is offered only when the whole occupancy (duration + buffer) ends by 22:00. Starts begin at 16:00, the start of
the window, and advance by the grid.

| # | Occupancy | Last start | Last occupancy ends | Starts per day |
|---|---:|---|---|---:|
| 1, 7 | 40 min | 21:15 | 21:55 | 22 |
| 2, 5 | 55 min | 21:00 | 21:55 | 21 |
| 3, 6 | 70 min | 20:45 | 21:55 | 20 |
| 4 | 100 min | 20:15 | 21:55 | 18 |
| 8 | 25 min | 21:30 | 21:55 | 23 |

### Time zone and DST (`Africa/Cairo`)
- Hours are wall-clock times. Booking converts each date to UTC with the IANA rules of that date (DEC-016).
- Egypt observes summer time (UTC+3 from the last Friday of April to the last Thursday of October, otherwise UTC+2). So
  16:00 local is 14:00Z in winter and 13:00Z in summer.
- The local hours never change.
- The DST transitions happen around midnight, far from the 16:00–22:00 window, so no offered slot can fall into a
  skipped or repeated hour.
- The server's time-zone data must be current (keep the OS or ICU tz database updated).

## 3. Awaiting content approval (do not publish or invent)
- Final long-form marketing description and homepage copy.
- Brand logo source, final photography, permission for any patient photos, image credits, copyright wording and the
  final asset selection. The current mark, favicon and colour palette are **provisional** and are not presented as the
  clinic's logo or brand.
- Detailed treatment claims, specialist status, awards, medical promises, prices, taxes and payment options.
- The **privacy notice**: `/privacy` is a labelled draft describing the implemented system. It needs owner and legal
  approval (controller identity and legal basis, retention and deletion, patient requests, messaging provider, hosting,
  minors) before public launch.

The site's one-line description «عيادة أسنان في مركز منوف، محافظة المنوفية» and its page descriptions are plain factual
microcopy composed from the approved name, doctor, address and hours. They are not approved marketing copy.

## 4. Deferred (later phases or vendor decisions)
- **Messaging and OTP vendor.** This awaits the CashMisr discussion. Until a vendor is approved, **public online booking
  stays off in production**. OTP is never bypassed, and the development test transport is never enabled in production.
  Staff booking (MVP-010) works without OTP.
- **Granting a real doctor login.** The `doctor` role and doctor link exist (EDHR-002A, DEC-030); no production
  account has been granted it. The owner does that deliberately with the CLI.
- **Public website follow-ups** (after MVP-016, DEC-028): marketing content, the final logo, palette and photography,
  structured data, a canonical URL, sitemap and robots rules once a domain and host are approved.
- Prelaunch stabilization. The website is **not** live or launch-ready.

## 5. Provisioning runbook (owner/operator)

The command runs offline against the database in `ConnectionStrings__DentalClinic` and exits without starting the web
server.
- There is no HTTP endpoint, no startup seed and no automatic migration.
- It never deletes, deactivates, shortens or re-times anything.
- It never edits existing values. Differences are reported as conflicts to resolve in the admin UI, which checks
  upcoming appointments.
- It never touches Booking data or the booking policy.
- No credentials appear in arguments. `--actor` is a username, never a password.

**Prerequisites**
1. Back up the database, then apply **all** migrations (Clinic, Booking, Patients, IdentityAccess) as described in the
   backend README. `ClinicProvisioningKeys` adds the reconciliation keys.
2. No `Booking__Availability__*` settings may remain. The API refuses to start while any is set (MVP-012).
3. An active account with `clinic.configure` (`clinic_admin` or `owner`) exists (`admin provision`, IdentityAccess
   README). Provisioning is audited under it.

**Dry run** (read-only; prints every create, assign and hours change, every conflict, the read-only policy, the slot
fit and a plan fingerprint):
```bash
dotnet run --project src/backend/DentalClinic.Api -- clinic provision
```

**Apply exactly the previewed plan** (one transaction):
```bash
dotnet run --project src/backend/DentalClinic.Api -- clinic provision --apply --plan <fingerprint> --actor <admin username>
```
- The apply re-plans under the locks. If anything changed since the dry run (another fingerprint), it refuses and
  writes nothing.
- If the data already matches, it reports "nothing to do" and writes nothing.
- Exit codes:
  - `0`: success or nothing to do;
  - `1`: usage error;
  - `2`: refused, nothing written;
  - `3`: database busy or unreachable, nothing written.

**Fresh database:** the dry run lists 22 changes:
- 1 doctor;
- 8 services;
- 8 assignments;
- 5 working-hour windows.

Apply them with the printed fingerprint.

**Already-populated database (no duplicates):**
- Rows carrying a provisioning key are reused. Missing pieces are added. Unrelated doctors, services and extra
  assignments are reported as notes and left unchanged.
- A row created earlier in the admin UI that has an approved name but no key is **never** adopted by guessing and never
  recreated. This applies to **active and inactive** rows alike, because a deactivated row keeps its id and historical
  appointments. The dry run refuses, names each row's id and whether it is active, and nothing is created while it
  exists.
- The approved name must belong to exactly **one** row: the keyed or adopted one. If another row with the same name
  exists next to it (active or not), the run is refused as ambiguous until that other row is renamed.
- If the unkeyed row is the approved one, adopt it explicitly. It keeps its id, appointments and history; only its key
  is set, which is audited as `updated`:
  ```bash
  dotnet run --project src/backend/DentalClinic.Api -- clinic provision --adopt-doctor <doctor id> --adopt-service service.consultation=<service id>
  ```
  Then apply with the same `--adopt-*` options and the new fingerprint.
  - Adoption is the **only** reuse path, and it never activates anything. An inactive row stays refused until someone
    deliberately reactivates it in the admin UI.
- If the old row is a different, retired record, rename it in the admin UI (for example add «قديم»). The run then
  creates the approved row and leaves the old one as it is.
- A keyed or adopted row whose name, duration, buffer, price or activation differs is a conflict. So are working hours
  of the doctor outside the approved windows. Fix them in the admin UI (or correct this document), then run the dry run
  again.

**Concurrency and locks (DEC-020):**
- Concurrent invocations are serialized by the `clinic.provisioning` advisory lock. The unique partial indexes on
  `provisioning_key` refuse duplicates even without it.
- Lock order inside the transaction:
  1. service rows `FOR UPDATE`, in ascending id order;
  2. the doctor's exclusive schedule lock.
- An in-flight booking finishes first. A booking that starts meanwhile waits and then sees the new hours.

**Verification:**
```sql
SELECT name, is_active, provisioning_key FROM clinic.doctors;
SELECT provisioning_key, name, duration_minutes, buffer_minutes, price, is_active FROM clinic.services ORDER BY provisioning_key;
SELECT count(*) FROM clinic.doctor_services;                    -- 8
SELECT weekday, start_local_time, end_local_time FROM clinic.doctor_working_hours ORDER BY weekday;  -- 0..4, 16:00-22:00
SELECT entity_type, change, count(*) FROM clinic.configuration_audit GROUP BY 1, 2;  -- 1 / 8 / 8 / 5 on a fresh database
```
Then:
- `GET /api/doctors` and `GET /api/services` show the real names, with no price or buffer.
- In the admin portal, the services show no price and a 10-minute buffer.
- `GET /api/availability?doctorId=…&serviceId=…&date=<a Sunday>` starts at 16:00 local. A Friday returns no slots.
- `GET /api/booking/capabilities` stays `onlineBooking: false` until an approved OTP vendor and transport exist.

**Partial failure and recovery:**
- The apply is one transaction, so a failure (a crash, a lost connection, a lock timeout) leaves **no** partial data and
  no audit rows.
- Run the dry run again: it shows the same plan. Then apply.
- Re-running is always safe, because rows that already exist are never created twice.

**Rollback:**
- Provisioned rows are ordinary clinic data. To retire them, use the admin UI: deactivate, unassign and delete hours.
  The UI refuses changes that would invalidate upcoming appointments. Never delete them in SQL.
- The `ClinicProvisioningKeys` migration can be rolled back (`database update 20261125055641_ClinicAdministration`).
  That drops only the keys, not the data. Afterwards, a re-run sees unkeyed same-name rows and requires explicit
  `--adopt-*` options.
