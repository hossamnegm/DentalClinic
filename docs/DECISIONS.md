# Architecture decision log (initial)

DEC-001 — Booking confirmation: automatic on successful transactional commit; no human approval step. Approved by owner.

DEC-002 — Doctor cardinality: one currently, schema and API must support more later. Approved by owner.

DEC-003 — Backend/UI: ASP.NET Core + Angular. Approved by owner.

DEC-004 — Persistence: PostgreSQL + EF Core for overlapping interval exclusion constraint. Proposed technical choice in planning; confirm before implementation.

DEC-005 — Deployment style: modular monolith with vertical slices. Proposed technical choice in planning; confirm before implementation.

DEC-006 — PR policy: Claude implements; automated review plus architect oversight; owner must authorize merge. Approved process.

DEC-007 — Authentication: OTP for patient booking, separate authenticated admin access. Proposed; provider and policy pending.

DEC-008 — Timezone: clinic-local hours with UTC booking instants; Africa/Cairo provisional, needs confirmation.

DEC-009 — No production payment, medical records or multi-clinic SaaS in MVP. Proposed MVP scope, confirm client requirements.

Any change to an approved decision requires an explicit owner decision and an update here.
