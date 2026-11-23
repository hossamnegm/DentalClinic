# Identity & Access module

**Owns:** admin users, roles, permissions and security audit (see [docs/ARCHITECTURE.md](../../../../docs/ARCHITECTURE.md#module-boundaries)).

**Status:** placeholder — no features, tables or business rules yet.

## Rules
- References `DentalClinic.BuildingBlocks` only. Never reference another module project or the API host.
- Owns its own PostgreSQL schema and `DbContext`; no other module reads or writes its tables directly.
- Cross-module needs go through an explicit public contract exposed by the owning module.

## Layout (vertical slices)
```
Features/
  <FeatureName>/
    <FeatureName>Endpoint.cs   # minimal API mapping, called from IdentityAccessModule.MapIdentityAccessEndpoints
    <FeatureName>Handler.cs    # request handling for this one use case
    <FeatureName>Request.cs / Response.cs
Persistence/                   # IdentityAccessDbContext, entity configurations, migrations
IdentityAccessModule.cs                  # DI + endpoint composition entry point
```
