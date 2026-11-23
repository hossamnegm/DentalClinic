# Backend — modular monolith

One deployable ASP.NET Core host (`DentalClinic.Api`) composed of five modules. Module ownership is defined
in [docs/ARCHITECTURE.md](../../docs/ARCHITECTURE.md#module-boundaries); this file describes how that is
laid out in code.

```
src/backend/
  DentalClinic.sln
  DentalClinic.Api/                  host: Program.cs, health endpoints, problem details, OpenAPI (dev)
  BuildingBlocks/
    DentalClinic.BuildingBlocks/     technical plumbing only (PostgreSQL/EF Core wiring, DB health check)
  Modules/
    Clinic/                          DentalClinic.Modules.Clinic
    Booking/                         DentalClinic.Modules.Booking
    Patients/                        DentalClinic.Modules.Patients
    Notifications/                   DentalClinic.Modules.Notifications
    IdentityAccess/                  DentalClinic.Modules.IdentityAccess
tests/backend/
  DentalClinic.Api.Tests/            host smoke tests, persistence wiring, module-boundary tests
```

## Dependency rules

```
DentalClinic.Api ──► Modules.* ──► BuildingBlocks
        └─────────────────────────► BuildingBlocks
```

- A module **never** references another module or the API host. `ModuleBoundaryTests` fails the build if a
  module assembly uses a type from another module.
- `BuildingBlocks` holds no business rules and never references a module.
- Each module owns its PostgreSQL schema and its own `DbContext`. No module reads another module's tables.
  When a module needs another module's data, the owning module exposes an explicit contract (for example a
  small public query interface) — this will be designed in the first feature that needs it.
- No generic repository, mediator library, microservices or message broker (docs/ARCHITECTURE.md).

## Module entry point

Each module exposes two extension methods, called from `Program.cs`:

- `Add<Module>Module(IServiceCollection, IConfiguration)` — registers the module's services and `DbContext`.
- `Map<Module>Endpoints(IEndpointRouteBuilder api)` — maps the module's feature endpoints onto the `/api` group.
  Routes follow the API contract (e.g. `/api/services`, `/api/appointments`), not a module prefix.

## Vertical slices

One folder per use case inside the owning module, containing everything that use case needs:

```
Modules/Booking/
  Features/
    CreateAppointment/
      CreateAppointmentEndpoint.cs
      CreateAppointmentHandler.cs
      CreateAppointmentRequest.cs
  Persistence/
    BookingDbContext.cs
    Migrations/
  BookingModule.cs
```

Prefer plain classes injected by DI; add a shared abstraction only once two slices genuinely need it.

## Persistence

- Connection string key: `ConnectionStrings:DentalClinic` (env var `ConnectionStrings__DentalClinic`, or
  user-secrets in development). Never committed.
- `AddDentalClinicPostgres` registers one shared `NpgsqlDataSource` (connection pool) and the `postgres`
  readiness check.
- A module registers its context with `services.AddModuleDbContext<XDbContext>(schema: "x")`; the context
  calls `modelBuilder.HasDefaultSchema("x")`. Each module's migration history lives in
  `x.__ef_migrations_history`, so module migrations are independent.
- No business tables exist yet. The first migration arrives with the first feature that needs one.

Adding a migration (once a module has a `DbContext`):

```bash
dotnet tool restore
dotnet ef migrations add <Name> \
  --project src/backend/Modules/<Module> \
  --startup-project src/backend/DentalClinic.Api \
  --context <Module>DbContext \
  --output-dir Persistence/Migrations
```

## HTTP conventions

- Errors are RFC 9457 `application/problem+json` (including 404/405 and unhandled exceptions, which return a
  generic 500 with a `traceId` and no exception details). Feature PRs add a stable machine-readable `code`
  extension for business errors (e.g. slot conflict → 409), per docs/BOOKING_WORKFLOW.md.
- `GET /health` — liveness (no dependencies). `GET /health/ready` — readiness (PostgreSQL). 503 when unhealthy.
  Responses contain status and generic descriptions only, never connection details.
- OpenAPI document at `GET /openapi/v1.json`, **Development environment only**.
- `TimeProvider` is registered as a singleton; use it instead of `DateTime.UtcNow` so time-dependent rules are
  testable.
