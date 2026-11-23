# DentalClinic

Arabic-first dental clinic website with online booking and a clinic administration portal.
Requirements and architecture: [docs/](docs/) (start with [PRD](docs/PRD.md) and
[ARCHITECTURE](docs/ARCHITECTURE.md)). Agent/reviewer rules: [CLAUDE.md](CLAUDE.md), [AGENTS.md](AGENTS.md).

> Status: workspace bootstrap (MVP-001). No booking features are implemented yet.

## Repository layout

| Path | Contents |
| --- | --- |
| `src/backend/` | ASP.NET Core modular monolith — see [src/backend/README.md](src/backend/README.md) |
| `src/web/` | Angular workspace: public site (`/`) and admin portal (`/admin`) — see [src/web/README.md](src/web/README.md) |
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

Build, test and run (same in both shells):

```
dotnet tool restore
dotnet build src/backend/DentalClinic.sln
dotnet test --solution src/backend/DentalClinic.sln
dotnet run --project src/backend/DentalClinic.Api --launch-profile http
```

`dotnet test` reports one test as skipped by default. To include the live-database readiness test, set
`DENTALCLINIC_TEST_POSTGRES` for the test run. This reuses the password variable from the previous block:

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
```

PowerShell:

```powershell
Invoke-RestMethod http://localhost:5080/health
Invoke-RestMethod http://localhost:5080/health/ready
```

| URL | Expected |
| --- | --- |
| http://localhost:5080/health | `200` `{"status":"Healthy",...}` (no database needed) |
| http://localhost:5080/health/ready | `200` when PostgreSQL is reachable, `503` otherwise |
| http://localhost:5080/openapi/v1.json | OpenAPI document (Development only) |

### 3. Frontend

Same commands in both shells. Use a second terminal if the API is still running:

```
cd src/web
npm ci
npm run build
npm run test:ci
npm start
```

- `npm run build` writes the production build to `src/web/dist/`.
- `npm run test:ci` runs the unit tests (Vitest) once.
- `npm start` serves http://localhost:4200 and proxies `/api` and `/health` to the API on port 5080.

If port 4200 is already taken, use `npx ng serve --port 4300` instead of `npm start`.

## Configuration and environment variables

No secrets are committed. Configuration follows standard ASP.NET Core precedence
(appsettings → user-secrets in Development → environment variables).

| Name | Used by | Purpose |
| --- | --- | --- |
| `ConnectionStrings__DentalClinic` | API | PostgreSQL connection string (or user-secrets key `ConnectionStrings:DentalClinic`). If missing the API still starts; `/health/ready` reports unhealthy. |
| `ASPNETCORE_ENVIRONMENT` | API | `Development` enables OpenAPI. Set by the `http` launch profile. |
| `POSTGRES_DB`, `POSTGRES_USER`, `POSTGRES_PASSWORD`, `POSTGRES_PORT` | `compose.yaml` via `.env` | Local database container. `POSTGRES_PASSWORD` is required. |
| `DENTALCLINIC_TEST_POSTGRES` | backend tests | Optional connection string; enables the live-database readiness test (otherwise reported as skipped). |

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
