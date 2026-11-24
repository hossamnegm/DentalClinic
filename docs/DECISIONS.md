# Architecture decision log (initial)

DEC-001 — Booking confirmation: automatic on successful transactional commit; no human approval step. Approved by owner.

DEC-002 — Doctor cardinality: one currently, schema and API must support more later. Approved by owner.

DEC-003 — Backend/UI: ASP.NET Core + Angular. Approved by owner.

DEC-004 — Persistence: PostgreSQL + EF Core (Npgsql provider), chosen for the overlapping-interval exclusion constraint. **Approved** by architect review of PR #5 (2026-11-23).

DEC-005 — Deployment style: modular monolith with vertical slices. **Approved** by architect review of PR #5 (2026-11-23).

DEC-006 — PR policy: Claude implements; automated review plus architect oversight; owner must authorize merge. Approved process.

DEC-007 — Authentication: OTP for patient booking, separate authenticated admin access. Proposed; provider and policy pending. Until it is implemented, the admin portal must not expose any admin data or endpoints. Backend authorization and a frontend route guard are both required first.

DEC-008 — Timezone: clinic-local hours with UTC booking instants. Africa/Cairo is provisional. **The clinic timezone remains unconfirmed until the clinic's location is established** (architect review of PR #5, 2026-11-23). Do not hard-code it as permanent policy.

DEC-009 — No production payment, medical records or multi-clinic SaaS in MVP. Proposed MVP scope, confirm client requirements.

DEC-010 — Public page rendering: use build-time static **prerendering** for real public (SEO) pages, introduced by the first feature that adds real public content. Do not use Node SSR for the placeholder bootstrap. Booking and admin areas stay client-side rendered. Static hosting must provide an SPA route fallback. Approved by architect review of PR #5 (2026-11-23).

DEC-011 — Database naming: PostgreSQL `snake_case` for tables, columns, indexes and constraints, starting with the first migration. Approved by architect review of PR #5 (2026-11-23).

DEC-012 — Locale and number formatting: Arabic-first with `ar-EG` provisionally, pending the same location confirmation as DEC-008. Phone numbers, appointment times and booking references use **Latin digits**. Telephone numbers are stored normalized as E.164 and displayed left-to-right. Approved by architect review of PR #5 (2026-11-23).

DEC-013 — API error contract: RFC 9457 ProblemDetails with a stable, non-localized `code` extension using `domain.snake_case` values (e.g. `booking.slot_unavailable`). Feature PRs add contract tests that pin status code and `code` together. Approved by architect review of PR #5 (2026-11-23).

DEC-014 — Verification while GitHub Actions is unavailable: GitHub Actions is blocked by an account billing restriction. Until it is restored, PRs are verified by **local** builds and tests. Each PR reports the commit SHA, exact commands, sanitized outputs and tool versions. CI status is reported as **NOT RUN**, never as passed. The repository owner retains merge approval. Temporary; recorded at the architect's request in the PR #5 review (2026-11-23).

DEC-015 — Cross-module reads through owner-defined contracts projects. Each module may publish a `DentalClinic.Modules.<Owner>.Contracts` project containing only interfaces, records and enums. It has no project or package references and contains no entities or persistence. The owning module implements and registers the contract through DI. Other modules may reference contracts projects only, never another module's implementation or tables, and `ModuleBoundaryTests` enforces this. The first contract is `IClinicScheduleReader` (Clinic → Booking, Issue #10). **Proposed** in the MVP-003 PR; pending architect and owner approval.

DEC-016 — Availability policy and DST handling. The clinic time zone (IANA id), slot grid increment, minimum lead time and maximum days ahead are explicit `Booking:Availability` settings with bounds and **no code defaults**. Production fails closed (HTTP 503 `booking.availability_not_configured`) until they are set. `appsettings.Development.json` holds provisional local-only placeholders: `Africa/Cairo`, 15, 60 and 30. These are not approved policy. DST: candidates whose local start is non-existent or ambiguous, or whose occupied interval spans an offset change, are not offered. Candidate starts begin at each permitted segment's start. **Proposed** in the MVP-003 PR; the policy values and the grid-anchoring rule await owner decisions (PRD "unresolved product decisions", DEC-008).

DEC-017 — Patient verification and booking transaction design (MVP-004).

- **OTP:** 6 random digits, stored as **HMAC-SHA256 keyed by a server-side secret**. The secret lives outside the
  database and Git; challenges record their key id, and rotation is supported. A missing key fails closed.
  Comparison is constant-time and attempts are counted under a row lock. Cooldown and hourly limits are checked
  under a per-phone advisory lock. (Revised after architect review: the earlier salted SHA-256 was brute-forceable
  from a database copy.)
- **Proof:** a 256-bit bearer token, stored hashed, with a short lifetime. A proof books one appointment, enforced
  by a unique `appointments.verification_proof_id`.
- **Booking transaction:** calendar entry, appointment, idempotency record and outbox event are written in one
  PostgreSQL transaction. **All validation runs inside each commit attempt**, after the idempotency-key lock and
  a shared per-doctor schedule lock, with a fresh clock, policy, proof and schedule. Schedule writers must take
  that lock exclusively (`ClinicScheduleLock`). The exclusion constraint is the final arbiter.
- **Errors:** 23P01 is a slot conflict (409). 40P01 retries the whole transaction, bounded; after that it is 409
  only if a conflict is confirmed, otherwise 503.
- **Idempotency:** a replay requires the same fingerprint and the same proof. Within the receipt retention
  window an authentic but **expired** proof may replay only that identical committed request; it never authorizes
  anything new.
- **Outbox:** at-least-once delivery, with leases, `SKIP LOCKED`, exponential backoff and a dead letter.
- **Fail closed:** production stays unavailable until an approved provider and policies exist. A Development-only,
  explicitly opted-in, loopback-restricted test transport is the only way to exercise the flow.

**Proposed** in the MVP-004 PR; pending architect and owner approval. The provider choice and all policy values
remain owner decisions.

Any change to an approved decision requires an explicit owner decision and an update here.
