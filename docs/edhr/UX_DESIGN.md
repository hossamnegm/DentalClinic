# EDHR UX design (proposed)

Extends the existing Angular admin portal and design system (`src/web/src/styles`, `dc-*` classes, `shared/ui`,
`AdminLayout`). No redesign of public or existing admin pages. Arabic first, RTL, responsive, WCAG 2.2 AA target
(same baseline as [../ui/ACCESSIBILITY.md](../ui/ACCESSIBILITY.md)). All examples are fictional.

## 1. Routes and permissions

| Route (lazy, under the guarded admin layout) | Screen | Permission |
|---|---|---|
| `/admin/patients` | Directory and search | `patients.read` |
| `/admin/patients/new` | Registration with duplicate review | `patients.write` |
| `/admin/patients/review` | Reconciliation queue | `patients.identity.verify` |
| `/admin/patients/:id` | Profile (demographics, contacts, bookings) | `patients.read` |
| `/admin/patients/:id/merge` | Compare and merge | `patients.merge` |
| `/admin/patients/:id/history` | Medical history and alerts | `clinical.read` |
| `/admin/patients/:id/encounters`, `/:encounterId` | Visits and editor | `clinical.read` (editing `clinical.write`) |
| `/admin/patients/:id/chart` | Odontogram | `clinical.read` |
| `/admin/patients/:id/perio` | Periodontal chart | `clinical.read` |
| `/admin/patients/:id/files` | Images and documents | `clinical.attachments.read` |
| `/admin/patients/:id/plans` | Treatment plans | `clinical.read` |
| `/admin/patients/:id/prescriptions` | Prescriptions | `clinical.read` (`clinical.prescribe`) |
| `/admin/patients/:id/consents` | Consents | `clinical.read` |
| `/admin/patients/:id/timeline` | Timeline | `patients.read` (content filtered by permission) |
| `/admin/follow-ups` | Follow-up list | `followups.manage` |
| `/admin/audit` | Access audit | `audit.read` |

`:id` is the opaque patient id. Document titles are generic ("ملف المريض"), never names. All admin routes stay
client-rendered and `noindex` (DEC-028).

Sidebar: add «المرضى», «المتابعات», «سجل الوصول», each hidden without permission.

## 2. Link from appointment details

In `appointment-detail-dialog`: a «فتح ملف المريض» link (`patients.read`); «من صاحب الزيارة؟» subject action
(`appointments.subject.assign`, only while confirmed/checked-in); for doctors «بدء/فتح الزيارة». When the subject
differs from the booking record, both are shown with labels. Without permission nothing clinical is requested.

## 3. Screen layout

**Patient header (persistent):** name, record number (LTR), age ("تقريبي" when estimated), sex, identity badge, merged
or archived notice. **Alert banner** below it for clinical readers: text list, icon and wording (not colour alone),
`role="region"` labelled «تنبيهات طبية»; states "لا توجد تنبيهات مسجلة" (distinct from "لم يُسجَّل التاريخ الطبي") and
"تعذّر تحميل التنبيهات" (blocking warning). Reception sees no banner and no placeholder.

**Tabs:** a navigation list with the routes above; on narrow screens a select-like menu.

| Screen | Key behaviour |
|---|---|
| Directory | One search field with type hint; results with record number, name, age, masked phone (last 4); explicit open; recent list; no total count |
| Register | Short required set first; optional sections collapsed; duplicate panel before create with "open existing" as the primary action |
| Review queue | Case type, declared name, linked record, actions with reason; nothing preselected |
| Merge | Two columns, differences highlighted in text, direction stated in a sentence, typed record number to confirm |
| History | Category cards; each item shows presence, source, clinician, date, revision link; add/revise dialog |
| Encounter editor | Sections in clinical order; sticky bar with save state, finalize; finalize dialog summarizes and repeats alerts; finalized view read-only with version switcher and «تعديل (ملحق)» requiring a reason |
| Files | Grid and table; upload with category first; per-file status (uploading, scanning, rejected, available); no preview until available; download warns it leaves the system |
| Plans | Version selector; items with priority, sequence, sessions, status; decisions recorded per item |
| Prescription | Allergy and medication panel beside the form; no suggestions or autocomplete of doses; review step; issued view with print and cancel/replace |
| Consents | Template version, signer, evidence upload; status and withdrawal with reason; print summary |
| Timeline | Filters, grouped by date, "load more" cursor paging |

## 4. Odontogram and periodontal charting

- The dental chart follows anatomical convention (patient's right on the viewer's left). It is rendered in a
  **`dir="ltr"` container inside the RTL page** and is never mirrored; sides are labelled «يمين المريض» / «يسار
  المريض». `[CL]` to confirm.
- Teeth are buttons in a grid with accessible names such as «سن 36، تسوس على السطح الإطباقي، مخطط له حشو». Arrow keys
  move between teeth and arches, Enter opens the tooth panel, Escape returns focus. Surfaces are toggle buttons with
  `aria-pressed` and text labels.
- A table view lists the same data for screen readers, small screens and printing. State never relies on colour alone
  (pattern, symbol and legend).
- Small screens: one quadrant at a time; targets at least 44 px.
- Periodontal: numeric grid with `inputmode="numeric"`, auto-advance in a documented order, Shift+Tab back, bleeding
  by a key toggle with visible state, blank = not measured, comparison table with signed differences in text.

## 5. States (every screen)

| State | Presentation |
|---|---|
| Loading | `dc-skeleton`, polite live status |
| Empty | `dc-empty-state` with wording that says "not recorded" |
| Error | `role="alert"`, retry; never stale content presented as current |
| Not configured (503) | Honest unavailable message; no retry loop (as booking) |
| Version conflict (412) | Notice, server version, keep typed text visible, explicit reload |
| Business conflict (409/422) | Message mapped from the stable `code` |
| Permission (403) | Permission page; shown data cleared |
| Not found (404) | Neutral not-found; no hint of existence |
| Offline/uncertain write | "Result unknown — reload"; retry uses the same idempotency key |
| Finalized / merged / archived | Read-only banner explaining what is possible |

## 6. Accessibility and clinician workflow

- Visible labels, `aria-describedby` errors, focus moves to the first error and to new views, focus returns after
  dialogs, 44 px targets, 200 % zoom reflow, reduced motion.
- Keyboard-only completion of search → open → encounter → chart → finalize is an acceptance test. Shortcuts are
  optional, documented, disableable and never single-character in text fields.
- Latin digits, LTR isolation for phones, record numbers, tooth codes, doses and times (`bdi`); mixed Arabic/Latin
  medication names remain readable.
- Admin route changes must move focus to the new content (an existing known gap that these screens must close).
- Privacy at the chair: quick "lock/sign out" action; no patient list on the dashboard.
- Printing uses a dedicated print layout with record number, date, version and page numbers.
