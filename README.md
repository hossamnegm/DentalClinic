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

All commands run from the repository root unless stated otherwise.

### 1. Database (PostgreSQL 18 in Docker)

```bash
cp .env.example .env            # PowerShell: Copy-Item .env.example .env
# edit .env and set POSTGRES_PASSWORD to a value of your choice
docker compose up -d
docker compose ps               # postgres should become "healthy"
```

`.env` is git-ignored. The container listens on `127.0.0.1:5432` only.

### 2. Backend

```bash
dotnet tool restore             # installs the pinned dotnet-ef tool
dotnet user-secrets --project src/backend/DentalClinic.Api set "ConnectionStrings:DentalClinic" \
  "Host=localhost;Port=5432;Database=dentalclinic;Username=dentalclinic;Password=<POSTGRES_PASSWORD from .env>"
dotnet build src/backend/DentalClinic.sln
dotnet test --solution src/backend/DentalClinic.sln
dotnet run --project src/backend/DentalClinic.Api --launch-profile http
```

Then:

| URL | Expected |
| --- | --- |
| http://localhost:5080/health | `200` `{"status":"Healthy",...}` (no database needed) |
| http://localhost:5080/health/ready | `200` when PostgreSQL is reachable, `503` otherwise |
| http://localhost:5080/openapi/v1.json | OpenAPI document (Development only) |

### 3. Frontend

```bash
cd src/web
npm ci
npm start                       # http://localhost:4200 — proxies /api and /health to :5080
npm run build                   # production build to src/web/dist/
npm run test:ci                 # unit tests (Vitest), single run
```

If port 4200 is taken: `npx ng serve --port 4300`.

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
