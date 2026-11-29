# DentalClinic

Arabic-first dental clinic website with online booking and a clinic administration portal.
Requirements and architecture: [docs/](docs/) (start with [PRD](docs/PRD.md) and
[ARCHITECTURE](docs/ARCHITECTURE.md)). Agent/reviewer rules: [CLAUDE.md](CLAUDE.md), [AGENTS.md](AGENTS.md).

> Status (through MVP-016): the Arabic public website shows the approved clinic identity, doctor, services (from the
> catalog API), contact details and a privacy **draft**, with its static pages prerendered at build time (DEC-028).
> Public catalog, availability, phone verification (OTP), transactional booking and patient
> self-service work **locally** with a development-only test transport. The admin portal has the appointment calendar
> (status changes, cancel, reschedule, manual No-show after 15 minutes), staff booking (normal and same-day immediate with a reason), manual blocks, exact appointment reports (`/admin/reports`, DEC-027), doctors/services/working hours/closures and the
> **booking settings** (slot grid, lead time, horizon; database-backed, DEC-024). The approved clinic data (Dr Ahmed
> Hashem, eight services, Sunday–Thursday 16:00–22:00) is provisioned by an owner-run command (MVP-013,
> [docs/CLINIC_PROFILE.md](docs/CLINIC_PROFILE.md)). Online booking stays **disabled (fail closed)** in production until
> the owner approves an SMS/WhatsApp provider. No real message is ever sent. The public website is not launch-ready:
> privacy approval, final logo and photography, domain and hosting are still open.

## Repository layout

| Path | Contents |
| --- | --- |
| `src/backend/` | ASP.NET Core modular monolith — see [src/backend/README.md](src/backend/README.md) |
| `src/web/` | Angular workspace: public site (`/`) and admin portal (`/admin`), design system, clinic identity and provisional logo and palette — see [src/web/README.md](src/web/README.md) |
| `tests/backend/` | Backend tests (xUnit v3) |
| `compose.yaml` | Local PostgreSQL for development |
| `docs/` | Approved requirements, architecture and decisions |

## Prerequisites

| Tool | Version | Notes |
| --- | --- | --- |
| .NET SDK | 10.0.1xx or later 10.0 band | Pinned by `global.json` (.NET 10 LTS). |
| Node.js | 24 LTS (`>=22.22.3` or `>=24.15.0`) | `src/web/.nvmrc`. Angular 22 does **not** run on Node 18/20. |
| npm | 11 (bundled with Node 24) | |
| Docker | Docker Desktop / Engine with Compose v2 | Only for the local database. |

## First-time setup

Run every command from the **repository root** in the same terminal session, unless a step says otherwise.
Each step has a **Bash** block (Linux, macOS, Git Bash) and a **PowerShell** block (Windows PowerShell 5.1 or
PowerShell 7). Every line is a complete command, so you can paste a whole block. There are no line continuations and
nothing to replace by hand.

### 1. Database (PostgreSQL 18 in Docker)

Create `.env` (git-ignored) from the template, then open it and set `POSTGRES_PASSWORD` to a value of your choice.
Avoid `;`, `'` and `"` in the password because they break the connection string built in step 2.

Bash:

```bash
cp .env.example .env
```

PowerShell:

```powershell
Copy-Item .env.example .env
```

After setting the password, start the database. The same commands work in both shells:

```
docker compose up -d
docker compose ps
```

`docker compose ps` should show the `postgres` service as `healthy`. It listens on `127.0.0.1:5432` only.
The commands below assume the default `POSTGRES_DB`, `POSTGRES_USER` and `POSTGRES_PORT` values from `.env.example`.

### 2. Backend

Read the password from `.env` into the current shell and store the API connection string in .NET user-secrets
(outside the repository):

Bash:

```bash
POSTGRES_PASSWORD="$(grep -E '^POSTGRES_PASSWORD=' .env | cut -d= -f2- | tr -d '\r')"
dotnet user-secrets --project src/backend/DentalClinic.Api set "ConnectionStrings:DentalClinic" "Host=localhost;Port=5432;Database=dentalclinic;Username=dentalclinic;Password=$POSTGRES_PASSWORD"
```

PowerShell:

```powershell
$PostgresPassword = ((Get-Content .env) -match '^POSTGRES_PASSWORD=' | Select-Object -First 1) -replace '^POSTGRES_PASSWORD=', ''
dotnet user-secrets --project src/backend/DentalClinic.Api set "ConnectionStrings:DentalClinic" "Host=localhost;Port=5432;Database=dentalclinic;Username=dentalclinic;Password=$PostgresPassword"
```

Restore tools, build, and apply the database migrations (same in both shells). `dotnet ef` reads the
user-secrets connection string set above:

```
dotnet tool restore
dotnet build src/backend/DentalClinic.sln
dotnet ef database update --project src/backend/Modules/Clinic --startup-project src/backend/DentalClinic.Api --context ClinicDbContext
dotnet ef database update --project src/backend/Modules/Booking --startup-project src/backend/DentalClinic.Api --context BookingDbContext
dotnet ef database update --project src/backend/Modules/Patients --startup-project src/backend/DentalClinic.Api --context PatientsDbContext
```

This creates the `clinic`, `booking` and `patients` schemas and their tables. It is safe to re-run; already-applied migrations are skipped.
The database starts **empty**. See [Local sample data](#local-sample-data-development-only) to load fictional
doctors and services for local development.

Test and run (same in both shells):

```
dotnet test --solution src/backend/DentalClinic.sln
dotnet run --project src/backend/DentalClinic.Api --launch-profile http
```

Without a test database, `dotnet test` reports the real-PostgreSQL tests as **skipped**. These are the
readiness check, Clinic and Booking migrations, database constraints, working-hours and calendar-occupancy
concurrency, catalog and availability API tests.
To run them, set `DENTALCLINIC_TEST_POSTGRES` for the test run. The tests create temporary databases named
`dc_test_<guid>`, apply the migrations there, and drop them at the end. The `dentalclinic` database itself is
never modified. The commands below reuse the password variable from the previous block:

Bash:

```bash
DENTALCLINIC_TEST_POSTGRES="Host=localhost;Port=5432;Database=dentalclinic;Username=dentalclinic;Password=$POSTGRES_PASSWORD" dotnet test --solution src/backend/DentalClinic.sln
```

PowerShell:

```powershell
$env:DENTALCLINIC_TEST_POSTGRES = "Host=localhost;Port=5432;Database=dentalclinic;Username=dentalclinic;Password=$PostgresPassword"
dotnet test --solution src/backend/DentalClinic.sln
Remove-Item Env:DENTALCLINIC_TEST_POSTGRES
```

While the API is running, check it from a second terminal (or open the URLs in a browser):

Bash:

```bash
curl -s http://localhost:5080/health
curl -s http://localhost:5080/health/ready
curl -s http://localhost:5080/api/doctors
curl -s http://localhost:5080/api/services
curl -s "http://localhost:5080/api/availability?doctorId=00000000-0000-7000-8000-00000000d001&serviceId=00000000-0000-7000-8000-00000000a001&date=$(date +%F)"
```

PowerShell:

```powershell
Invoke-RestMethod http://localhost:5080/health
Invoke-RestMethod http://localhost:5080/health/ready
Invoke-RestMethod http://localhost:5080/api/doctors | ConvertTo-Json -Depth 5
Invoke-RestMethod http://localhost:5080/api/services | ConvertTo-Json -Depth 5
Invoke-RestMethod "http://localhost:5080/api/availability?doctorId=00000000-0000-7000-8000-00000000d001&serviceId=00000000-0000-7000-8000-00000000a001&date=$(Get-Date -Format yyyy-MM-dd)" | ConvertTo-Json -Depth 5
```

The availability example uses the ids from the local sample data below. The sample doctor works on Sundays
and Mondays only, so other days return an empty `slots` list.

| URL | Expected |
| --- | --- |
| http://localhost:5080/health | `200` `{"status":"Healthy",...}` (no database needed) |
| http://localhost:5080/health/ready | `200` when PostgreSQL is reachable, `503` otherwise |
| http://localhost:5080/api/doctors | `200` `{"items":[...]}`: active doctors (empty until data is provisioned) |
| http://localhost:5080/api/services | `200` `{"items":[...]}`: active services offered by at least one active doctor |
| http://localhost:5080/api/availability?doctorId=…&serviceId=…&date=yyyy-MM-dd | `200` bookable slots (UTC + clinic-local), or a problem with a stable `code`. Uses the database booking policy (`booking.booking_policy`, baseline `Africa/Cairo` / 15 / 60 / 30 from the migrations, edited at `/admin/booking-settings`); `503 booking.availability_not_configured` if that row is missing or invalid. See [Booking README](src/backend/Modules/Booking/README.md). |
| http://localhost:5080/openapi/v1.json | OpenAPI document (Development only) |

### Trying a real booking locally (development only)

Booking needs a verified phone, and OTP needs a **server-side HMAC key** that is never committed. Create a local key
once in user-secrets; the commands are in [Patients README, "OTP server key"](src/backend/Modules/Patients/README.md).
Locally, a **test transport** stands in for SMS: it never sends anything and keeps the code in memory. It is off
unless you opt in for the API process (Development environment only):

Bash:

```bash
Notifications__DevelopmentTransport__Enabled=true dotnet run --project src/backend/DentalClinic.Api --launch-profile http
```

PowerShell:

```powershell
$env:Notifications__DevelopmentTransport__Enabled = "true"
dotnet run --project src/backend/DentalClinic.Api --launch-profile http
```

Open http://localhost:4200/book, choose a time, then enter a name and an E.164 test number such as `+15550100001`.
After "إرسال رمز التحقق", read the code from the loopback-only development inbox in a second terminal:

```
curl -s -X POST http://localhost:5080/dev/otp-inbox/latest -H "Content-Type: application/json" -d "{\"phone\":\"+15550100001\"}"
```

PowerShell: `Invoke-RestMethod -Method Post http://localhost:5080/dev/otp-inbox/latest -ContentType application/json -Body '{"phone":"+15550100001"}'`

Without the opt-in, or in any other environment, `GET /api/booking/capabilities` returns `{"onlineBooking":false}`
and the page does not ask for patient data. See [Patients](src/backend/Modules/Patients/README.md),
[Notifications](src/backend/Modules/Notifications/README.md) and [Booking](src/backend/Modules/Booking/README.md).

### Local sample data (development only)

`scripts/dev/clinic-sample-data.sql` inserts **fictional** data: one doctor, two active services, one inactive
service and working hours with a split shift. It is idempotent and safe to re-run. Migrations and application
startup never apply it. **Never run it against staging or production.** The same commands work in both shells:

```
docker compose cp scripts/dev/clinic-sample-data.sql postgres:clinic-sample-data.sql
docker compose exec -T postgres psql -U dentalclinic -d dentalclinic -v ON_ERROR_STOP=1 -f clinic-sample-data.sql
```

The container path is written without a leading `/` on purpose, so Git Bash does not rewrite it into a Windows path.

### Admin portal locally (development only)

The admin portal (`/admin`) needs a staff account and HTTPS. Accounts are created **only** with the owner CLI;
there is no sign-up, seed or default password (DEC-018). Apply the IdentityAccess migration once:

```
dotnet ef database update --project src/backend/Modules/IdentityAccess --startup-project src/backend/DentalClinic.Api --context IdentityAccessDbContext
```

Then create a local, fictional account. You are prompted for the password twice, with no echo:

```
dotnet run --project src/backend/DentalClinic.Api -- admin provision --username local.admin --display-name "Local Admin"
```

The session and anti-forgery cookies are `Secure`, so run both servers over HTTPS. Trust the .NET dev certificate
once with `dotnet dev-certs https --trust`.

```
dotnet run --project src/backend/DentalClinic.Api --launch-profile https   # https://localhost:5081
cd src/web && npm run start:https                                          # https://localhost:4200
```

Open https://localhost:4200/admin and accept the `ng serve` self-signed certificate once. Over plain HTTP the
admin API answers `400 auth.https_required`. The other account commands (`reset-password`, `disable`,
`enable` and `revoke-sessions`) are in the
[IdentityAccess README](src/backend/Modules/IdentityAccess/README.md).

### Provisioning real clinic data

The approved catalog (one doctor, eight services, five weekly windows) is defined in
[docs/CLINIC_PROFILE.md](docs/CLINIC_PROFILE.md) and provisioned by the owner with an offline command. The command
runs a dry run by default, and its explicit apply commits exactly the previewed plan in one audited transaction:

```
dotnet run --project src/backend/DentalClinic.Api -- clinic provision                                          # dry run
dotnet run --project src/backend/DentalClinic.Api -- clinic provision --apply --plan <fingerprint> --actor <admin>
```

It is idempotent and refuses instead of guessing or overwriting. The runbook (prerequisites, populated databases,
recovery) is in the profile document. Later edits use the admin portal (Doctors, Services, Schedule). Never run
`scripts/dev/clinic-sample-data.sql` outside local development.

### 3. Frontend

Same commands in both shells. Use a second terminal if the API is still running:

```
cd src/web
npm ci
npm run build
npm run check:prerender
npm run test:ci
npm run check:contrast
npm start
```

- `npm run build` writes the production build to `src/web/dist/` and prerenders the static public pages (DEC-028; see
  [src/web/README.md](src/web/README.md), "Prerendering and hosting").
- `npm run check:prerender` verifies those built pages (run it after the build; no dependencies).
- `npm run test:ci` runs the unit tests (Vitest) once.
- `npm run check:contrast` checks the design-token colour pairs against WCAG AA (no dependencies).
- `npm start` serves http://localhost:4200 and proxies `/api` and `/health` to the API on port 5080.
- `npm run start:https` serves https://localhost:4200 and proxies to the API's `https` profile (port 5081). The
  admin portal requires it (see "Admin portal locally").

If port 4200 is already taken, use `npx ng serve --port 4300` instead of `npm start`.

## Configuration and environment variables

No secrets are committed. Configuration follows standard ASP.NET Core precedence
(appsettings → user-secrets in Development → environment variables).

| Name | Used by | Purpose |
| --- | --- | --- |
| `ConnectionStrings__DentalClinic` | API | PostgreSQL connection string (or user-secrets key `ConnectionStrings:DentalClinic`). If missing the API still starts; `/health/ready` reports unhealthy. |
| `ASPNETCORE_ENVIRONMENT` | API | `Development` enables OpenAPI. Set by the `http` launch profile. |
| `POSTGRES_DB`, `POSTGRES_USER`, `POSTGRES_PASSWORD`, `POSTGRES_PORT` | `compose.yaml` via `.env` | Local database container. `POSTGRES_PASSWORD` is required. |
| ~~`Booking__Availability__*`~~ | API | **Superseded (MVP-012, DEC-024).** The booking policy is the database row `booking.booking_policy`, edited at `/admin/booking-settings`. If any `Booking__Availability__*` value is still set the API **refuses to start**; reconcile it with the admin page, then remove it (see the Booking README, "Rollout"). |
| `Patients__Otp__*` (`CodeLifetimeMinutes`, `MaxAttempts`, `ResendCooldownSeconds`, `MaxSendsPerPhonePerHour`, `ProofLifetimeMinutes`, `RequestsPerMinutePerClient`) | API | OTP policy (unapproved). **No defaults outside Development.** Missing means OTP and booking fail closed (503). |
| `Patients__OtpSecrets__CurrentKeyId`, `Patients__OtpSecrets__Keys__<id>` | API | **Required secret.** HMAC key(s) for stored OTP codes (base64, ≥ 32 random bytes). Never committed or stored in the database. Missing or invalid means OTP and booking fail closed (503). Rotation: see the Patients README. |
| `Notifications__DevelopmentTransport__Enabled` | API | `true` enables the in-memory test transport and the loopback dev inbox, **in Development only**. Ignored elsewhere. Never committed. |
| `Booking__Appointments__*`, `Booking__Outbox__*` | API | Technical settings with safe defaults (idempotency retention, per-client booking rate, outbox polling, backoff and leases). |
| `DENTALCLINIC_TEST_POSTGRES` | backend tests | Optional connection string for a user allowed to `CREATE DATABASE`. Enables all real-PostgreSQL tests, which run in temporary `dc_test_<guid>` databases. Without it those tests are reported as skipped. |

## Version decisions

| Component | Version | Reason |
| --- | --- | --- |
| .NET / ASP.NET Core / EF Core | 10 (LTS) | Long-term support through Nov 2028; .NET 11 is a short-term release. |
| Npgsql EF Core provider | 10.0.x | Matches EF Core 10. |
| PostgreSQL | 18 (`postgres:18-alpine`) | Current major; ships `btree_gist` needed for the booking overlap exclusion constraint. |
| Angular | 22.3 | Current major; standalone components, zoneless change detection, Vitest test runner. |
| Node.js | 24 LTS | Required by Angular 22. |
| xUnit | v3 on Microsoft.Testing.Platform | Selected in `global.json` (`test.runner`). |

## Continuous integration

`.github/workflows/ci.yml` builds and tests backend and frontend on pull requests (no deploy, no secrets).
**GitHub Actions is currently disabled for this repository (billing)**, so builds and tests are run
locally with the commands above and the results are reported in each PR.
