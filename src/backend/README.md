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
    Clinic.Contracts/                DentalClinic.Modules.Clinic.Contracts (schedule reader for Booking)
    Patients.Contracts/              DentalClinic.Modules.Patients.Contracts (proof verification, patient contact)
    Notifications.Contracts/         DentalClinic.Modules.Notifications.Contracts (OTP and notification transports)
    Booking/                         DentalClinic.Modules.Booking
    Patients/                        DentalClinic.Modules.Patients
    Notifications/                   DentalClinic.Modules.Notifications
    IdentityAccess/                  DentalClinic.Modules.IdentityAccess
    IdentityAccess.Contracts/        DentalClinic.Modules.IdentityAccess.Contracts (permissions, access guard, access audit)
tests/backend/
  DentalClinic.Api.Tests/            host smoke tests, persistence wiring, module-boundary tests
```

## Dependency rules

```
DentalClinic.Api ──► Modules.* ──► BuildingBlocks
        │               └────────► Modules.<Owner>.Contracts   (interfaces + records only)
        └─────────────────────────► BuildingBlocks
```

- A module **never** references another module's implementation or the API host. It may reference another
  module's `*.Contracts` project. `ModuleBoundaryTests` fails if:
  - a module's project file references anything other than `BuildingBlocks` or `*.Contracts`;
  - a module assembly uses a type from another module's implementation or the host;
  - a contracts project references any project or package, or contains anything but interfaces, records and
    enums.
- Contracts are owned and implemented by the owning module and registered through DI. The first one is
  `IClinicScheduleReader` (Clinic → Booking, MVP-003). Domain entities never move into contracts.
- `BuildingBlocks` holds no business rules and never references a module.
- Each module owns its PostgreSQL schema and its own `DbContext`. No module reads another module's tables.
  When a module needs another module's data, the owning module exposes an explicit contract in its
  `*.Contracts` project (see above).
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
- Naming: PostgreSQL `snake_case` for tables, columns, keys, foreign keys, indexes and constraints
  (docs/DECISIONS.md DEC-011). A context calls `modelBuilder.UseSnakeCaseNames()` (BuildingBlocks
  `SnakeCaseNaming`, no extra NuGet package) as the **last** line of `OnModelCreating`. Check and exclusion
  constraints are named explicitly in snake_case. The EF-owned `__ef_migrations_history` table keeps EF's
  column names.
- Deletes of referenced rows are `ON DELETE RESTRICT` (SQLSTATE 23001). Deactivate instead of deleting.
- Invariants EF cannot model, such as exclusion constraints, are added as reviewed raw SQL inside the
  migration, with a matching `Down`.
- Modules with migrations today: **Clinic** (`InitialClinicSchema`), **Booking** (`InitialBookingSchema`,
  `AddAppointmentsIdempotencyOutbox`) and **Patients** (`InitialPatientsSchema`).
  Module migrations are independent and can be applied in any order. See each module's README.

### Applying migrations

The same command works in both shells. It uses the user-secrets connection string (root README, step 2):

```
dotnet ef database update --project src/backend/Modules/Clinic --startup-project src/backend/DentalClinic.Api --context ClinicDbContext
dotnet ef database update --project src/backend/Modules/Booking --startup-project src/backend/DentalClinic.Api --context BookingDbContext
dotnet ef database update --project src/backend/Modules/Patients --startup-project src/backend/DentalClinic.Api --context PatientsDbContext
```

To roll a module back completely (development only), pass `0` as the target, for example
`dotnet ef database update 0 --project src/backend/Modules/Booking --startup-project src/backend/DentalClinic.Api --context BookingDbContext`.

Other useful commands (same in both shells; use `--project src/backend/Modules/Booking --context BookingDbContext`
for Booking):

```
dotnet ef migrations list --project src/backend/Modules/Clinic --startup-project src/backend/DentalClinic.Api --context ClinicDbContext
dotnet ef migrations has-pending-model-changes --project src/backend/Modules/Clinic --startup-project src/backend/DentalClinic.Api --context ClinicDbContext
dotnet ef migrations script --idempotent --project src/backend/Modules/Clinic --startup-project src/backend/DentalClinic.Api --context ClinicDbContext
```

- `migrations list` shows each migration and whether it is applied.
- `has-pending-model-changes` fails if the EF model has changes that no migration captures.
- `migrations script --idempotent` prints SQL that a DBA can review and apply.

The application never migrates the database automatically at startup.

### Adding a migration

These steps add a migration to a module that has a `DbContext`. Run them from the repository root after completing the
root README setup. `dotnet ef` builds the API host in the Development environment, so the user-secrets
connection string must be set. Edit the two values on the first line and paste the whole block:

Bash:

```bash
MODULE=Booking; MIGRATION=InitialCreate
dotnet tool restore
dotnet ef migrations add "$MIGRATION" --project "src/backend/Modules/$MODULE" --startup-project src/backend/DentalClinic.Api --context "${MODULE}DbContext" --output-dir Persistence/Migrations
dotnet ef migrations script --project "src/backend/Modules/$MODULE" --startup-project src/backend/DentalClinic.Api --context "${MODULE}DbContext"
```

PowerShell:

```powershell
$Module = 'Booking'; $Migration = 'InitialCreate'
dotnet tool restore
dotnet ef migrations add $Migration --project "src/backend/Modules/$Module" --startup-project src/backend/DentalClinic.Api --context "${Module}DbContext" --output-dir Persistence/Migrations
dotnet ef migrations script --project "src/backend/Modules/$Module" --startup-project src/backend/DentalClinic.Api --context "${Module}DbContext"
```

`MODULE` / `$Module` is the module folder name under `src/backend/Modules` (for example `Clinic`, `Booking`
or `IdentityAccess`). The last command prints the migration SQL. Review it before committing.

## HTTP conventions

- Errors are RFC 9457 `application/problem+json` (including 404/405 and unhandled exceptions, which return a
  generic 500 with a `traceId` and no exception details). Feature PRs add a stable machine-readable `code`
  extension for business errors (e.g. slot conflict → 409), per docs/BOOKING_WORKFLOW.md.
- `GET /health` — liveness (no dependencies). `GET /health/ready` — readiness (PostgreSQL). 503 when unhealthy.
  Responses contain status and generic descriptions only, never connection details.
- OpenAPI document at `GET /openapi/v1.json`, **Development environment only**.
- `TimeProvider` is registered as a singleton; use it instead of `DateTime.UtcNow` so time-dependent rules are
  testable.
- Business-policy settings that are not approved yet (for example the OTP policy) have no code defaults. Features
  that need them fail closed with 503 and a stable `code` until they are configured. The booking policy (grid, lead
  time, horizon, clinic zone) is NOT configuration since MVP-012: it is the database row `booking.booking_policy`
  (DEC-024), and a leftover `Booking:Availability` setting makes the API refuse to start.
