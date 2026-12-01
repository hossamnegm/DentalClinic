# Architecture contract (draft)

## Stack
- ASP.NET Core Minimal APIs, C#, EF Core, PostgreSQL
- Angular patient-facing site and admin portal; use SSR/prerender on public indexable pages where appropriate
- Modular monolith deployed as one backend; vertical slices per feature
- Transactional outbox and background worker for delivery and reminders

## Module boundaries
- Clinic: doctors, services, schedules, schedule exceptions.
- Booking: availability and appointment lifecycle, idempotency and calendar allocation.
- Patients: patient contact and verified identity.
- Notifications: outbox processing and external messaging integrations.
- Identity & Access: admin users, roles, permissions and security audit.

Modules own their schema/data. Cross-module direct table access should be avoided in business code: explicit contracts or local query projections. Do not introduce microservices, generic repository or distributed messaging infrastructure for MVP.

## Design rules
1. DoctorId is a first-class key even though only one doctor is configured initially.
2. Use UTC instants for appointments; weekly working hours represent clinic-local wall clock time. Resolve timezone from clinic configuration, not server machine time.
3. Availability is computed, not persisted as a table of all possible empty slots.
4. Availability previews are advisory. The booking command must revalidate all business rules inside its commit path.
5. PostgreSQL exclusion constraints protect against concurrent overlap for one doctor. Catch SQLSTATE 23P01 and return a stable 409 problem response. Never rely solely on AnyAsync before SaveChangesAsync.
6. Persist calendar occupation, appointment and outbox event in one PostgreSQL transaction.
7. Use a stable idempotency key and request fingerprint; a replay with a different payload must conflict.
8. Do not put credentials, OTP codes, patient PII or authentication tokens into logs.
9. Every feature PR includes migration impact, authorization, tests and clear acceptance-evidence.
10. No automatic merging or production deployment from agent-generated changes.

## Suggested repository structure
- src/backend: ASP.NET Core host and modular feature projects
- src/web: Angular app(s)
- tests: unit, integration and API tests
- docs: approved requirements/architecture/decisions
- .github: workflow and PR templates

## Required tests for critical booking path
- Overlapping concurrent bookings for same doctor: exactly one wins
- Adjacent appointments: allowed when no buffer and exclusive end
- Different doctors: overlapping allowed
- Service/break/holiday/working-hours constraints
- Cancellation/reschedule atomicity and race conditions
- Idempotency key reuse and mismatched request fingerprints
- Daylight-saving boundaries where applicable

## Staff authorization (implemented, EDHR-002A, DEC-030)
- Every `/api/admin` endpoint declares exactly one access rule (a permission, a session exception or an anonymous
  exception); the host refuses to start otherwise. Permissions come from current database roles on every request.
- Identity & Access publishes `IdentityAccess.Contracts`. Booking and Clinic use only those contracts: staff mutations
  revalidate access and write the access audit inside their own PostgreSQL transaction.
- Identity & Access validates doctor links through `Clinic.Contracts`; there is no cross-schema read or foreign key.
- Matrix and scope rules: [edhr/ROLES_AND_PERMISSIONS.md](edhr/ROLES_AND_PERMISSIONS.md).

## Patient identity (implemented, EDHR-002B, DEC-031)
- Patients owns record identity, contacts, channel grants and review cases; Booking owns the visit subject. They meet
  only through contracts that run in the caller's transaction (grant check, record guard, staff registry).
- Patients depends on `IdentityAccess.Contracts` (staff endpoints) and `Booking.Contracts` (review signals).
- Details and lock order: [edhr/IDENTITY_AND_MIGRATION.md](edhr/IDENTITY_AND_MIGRATION.md#0-implemented-in-edhr-002b).

## Proposed extension: Electronic Dental Health Record (Issue #37, DEC-029)

**Status: proposed, not approved, not implemented** (except the authorization foundation above). Detail: [edhr/ARCHITECTURE.md](edhr/ARCHITECTURE.md). The rules
above stay in force. The proposal:
- adds one module, **ClinicalRecords** (schema `clinical`), depending only on other modules' contracts; no existing
  module depends on it;
- extends Patients (stable identity independent of phone, channel grants, merge without rewriting), IdentityAccess
  (multiple roles, permissions, doctor-staff link, access audit) and Booking (additive appointment subject and read
  contracts);
- replaces the single `clinic_admin` policy on `/api/admin` with one declared permission per endpoint, default-deny;
- adds private object storage behind an abstraction with no provider chosen, failing closed;
- introduces no microservice, broker or other distributed infrastructure.

## Review boundary
A clean build is not sufficient for approval; reviewer checks business correctness, concurrency and security.
