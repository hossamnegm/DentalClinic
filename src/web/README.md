# DentalClinic web (Angular)

Patient-facing site (`/`, `/book`) and admin portal (`/admin`) in one Angular workspace. See the repository
[README](../../README.md) for setup and commands.

```
src/
  styles.scss                  global entry point (imports src/styles/*)
  styles/_tokens.scss          design tokens: brand palette + semantic tokens (the one place to re-skin)
  styles/_base.scss            element defaults, focus ring, reduced motion
  styles/_layout.scss          container, section, skip link, utilities
  styles/_components.scss      buttons, links, badges, cards, notices, form controls
app/
  app.routes.ts                top-level areas, each lazy-loaded
  core/brand/                  clinic identity (name, contact) + branded document titles
  shared/ui/                   brand-mark, brand-logo, icon, section-heading, empty-state
  layouts/                     public-layout, admin-layout (shells)
  features/public/             home, booking (presentation only) + public.routes.ts
  features/admin/              auth (session service, interceptor, guards), login, dashboard, appointments, clinic, reports, settings + admin.routes.ts
  features/not-found/
  testing/                     shared test helpers
scripts/check-contrast.mjs     WCAG contrast check of the token palette (npm run check:contrast)
public/favicon.svg             favicon (copy of the brand mark)
```

Conventions: standalone components, OnPush, zoneless; Arabic RTL by default (`index.html`); style with CSS
logical properties (`margin-inline-start`, not `margin-left`) and mobile-first `min-width` media queries.

## Design system

The visual identity is **temporary** (Issue #7). It was built so the real brand can replace it later without
changing any page layout. Nothing in the UI states clinic facts (doctors, prices, address, reviews) that the
owner has not provided.

### Re-branding: where to change what

| What | Where | Notes |
| --- | --- | --- |
| Clinic name, footer description | `src/app/core/brand/brand.config.ts` (`DEFAULT_BRAND`) | Used by header, footer, logo, document titles (`BrandTitleStrategy`). |
| Phone number, address | same file: `phoneE164`, `address` | `null` shows "يُعلن قريبًا". Phone must be E.164; it is shown LTR with Latin digits and a `tel:` link (DEC-012). |
| Colours | `src/styles/_tokens.scss`, section 1 (brand primitives) | Pages and components use only semantic tokens. Run `npm run check:contrast` after any change. |
| Logo mark | `src/app/shared/ui/brand-mark/brand-mark.ts` and `public/favicon.svg` | Keep a square `viewBox`. Colours come from `--dc-brand-mark-*` tokens. |
| Pre-boot title, browser theme colour | `src/index.html` (`<title>`, `theme-color`) | Only visible before the app starts. |
| Font | `--dc-font-sans` in `_tokens.scss` | System fonts today (no download, no font CDN). To self-host a licensed font, add `@font-face` there. |

A re-brand needs a rebuild and redeploy, but no page or component changes.
`src/app/core/brand/brand.spec.ts` proves this by rendering the site with a different `BrandConfig`.

### Palette (temporary) and contrast

| Token | Value | Use |
| --- | --- | --- |
| `--dc-brand-navy` | `#143447` | Headings, body text, footer and CTA surfaces |
| `--dc-brand-teal` | `#087E83` | Primary buttons, links, focus ring (4.86:1 on white, 4.63:1 on page) |
| `--dc-brand-teal-strong` | `#066A6E` | Hover / pressed (derived) |
| `--dc-brand-teal-deep` | `#0A5F63` | Teal text on aqua (derived: teal itself is only 4.36:1 on aqua) |
| `--dc-brand-aqua` | `#E6F6F4` | Highlights, badges, icon tiles |
| `--dc-brand-offwhite` | `#F7FAFB` | Page background |
| `--dc-brand-white` | `#FFFFFF` | Cards |
| `--dc-brand-slate` | `#435967` | Secondary text |
| `--dc-brand-gold` | `#CEAA71` | Decorative accent only (2.18:1 on white); never text on light surfaces |

`npm run check:contrast` checks the 22 foreground/background pairs the UI uses against WCAG AA and exits
non-zero if one fails.

### Tokens

All tokens live in `src/styles/_tokens.scss`. Components never use raw hex values or brand primitives.

- **Colour:** `--dc-color-*` (page, surface, heading, text, text-muted, primary, link, border, focus, disabled,
  warning, danger, inverse variants).
- **Typography:** `--dc-font-sans`, `--dc-text-xs` … `--dc-text-display` (fluid `clamp()` for headings),
  `--dc-leading-body: 1.75` for Arabic. Never letter-space Arabic text.
- **Spacing:** `--dc-space-1` … `--dc-space-9` (4px base), `--dc-section-space`, `--dc-gutter`.
- **Shape and elevation:** `--dc-radius-sm|md|lg|xl|pill`, `--dc-shadow-sm|md|lg`.
- **Motion:** `--dc-duration-fast|base|slow`, `--dc-ease-standard`. All are zero under
  `prefers-reduced-motion: reduce`.
- **Layout:** `--dc-container-max`, `--dc-header-height`, `--dc-tap-target` (44px).

### Components

| Component / class | Use |
| --- | --- |
| `.dc-btn` + `--primary`, `--secondary`, `--ghost`, `--inverse`, `--lg`, `--block` | On `<a>` for navigation and `<button>` for actions. `:disabled` / `aria-disabled="true"` look disabled. |
| `.dc-link` | Inline text link. |
| `.dc-badge` + `--neutral`, `--warning`, `.dc-badge__dot` | Status labels ("قريبًا", "غير متاح بعد"). |
| `.dc-card`, `.dc-card__title`, `.dc-icon-tile` | Content panels. |
| `.dc-notice` + `--warning` | Inline explanations, such as the admin preview banner. |
| `.dc-field`, `.dc-label`, `.dc-input`, `.dc-select`, `.dc-hint` | Form controls (44px tall, visible focus, disabled and invalid states). |
| `.dc-ltr` | Isolates LTR content (phone numbers, references, times) inside RTL text. |
| `.dc-choice` (+ `--compact`, `__body`, `__title`, `__meta`) | A native radio input styled as a selectable card. It keeps arrow-key navigation, the visible focus ring (`:has(:focus-visible)`), and checked and disabled states. |
| `.dc-skeleton` | Loading placeholder (44px tall). The shimmer is off under reduced motion. |
| `<dc-brand-mark>`, `<dc-brand-logo>` | Logo mark and logo lockup (mark + name + optional caption). |
| `<dc-icon name="…">` | Original 24px line icons, always `aria-hidden`. `arrow-forward` mirrors in RTL. |
| `<dc-section-heading>` | Eyebrow + h1/h2 + lead paragraph. |
| `<dc-empty-state>` | Honest "nothing here yet" panel with optional actions. |

### Preview the pages

```
cd src/web
npm start            # http://localhost:4200  (or: npx ng serve --port 4300)
```

| URL | Page |
| --- | --- |
| `/` | Home: hero, booking steps, planned capabilities, clinic information (shows "coming soon" until configured) |
| `/book` | Service → doctor → day → time, then (only when `GET /api/booking/capabilities` says `onlineBooking`) name + E.164 phone → OTP code → **Confirm** (`POST /api/appointments` with an `Idempotency-Key`) → the server's receipt with the booking reference. With online booking off, confirmation is disabled and no patient data is requested. See the root README, "Trying a real booking locally". |
| `/admin/login` | Staff sign-in (no registration, no recovery; accounts come from the owner CLI). |
| `/admin` | Signed-in dashboard: today's appointments, upcoming counts for the next 7 days (confirmed/checked-in/in-progress only; "100+" when the page is full) and today's exact status summary from the report API (real API, clinic time). Anonymous visitors are sent to `/admin/login`. |
| `/admin/reports` | MVP-015 (DEC-027): exact current-status counts for an inclusive clinic-local date range (defaults to the server's today); four KPI cards plus the other statuses. |
| `/admin/appointments` | Week calendar (7 columns from 64rem, a day-by-day agenda on phones) and day list; doctor filter, reference lookup, search over loaded results, "load more"; appointment detail with status change, cancel and reschedule; staff booking; manual blocks. |
| `/admin/doctors`, `/admin/services` | Doctors (+ working hours and closures) and services (duration, buffer, price), versioned edits. |
| `/admin/booking-settings` | MVP-012 (DEC-024): slot grid, minimum lead time and booking horizon from the database policy, saved with `expectedVersion` (412 → explicit reload), clinic time zone read-only. |
| `/anything-else` | 404 page (inside the admin shell for `/admin/...`) |

Accessibility checks and the manual verification checklist: [docs/ui/ACCESSIBILITY.md](../../docs/ui/ACCESSIBILITY.md).

## Guardrails

- Admin (DEC-018): the server authorizes every `/api/admin` call; `adminAuthGuard` is only UX. The session is an
  HttpOnly cookie the app never sees. The anti-forgery token lives **in memory only** and is fetched again after
  login. Nothing admin-related goes to localStorage, sessionStorage or IndexedDB (tests assert this). Any admin
  401 ends the session locally and returns to `/admin/login`. Logout revokes the server session and clears private
  data whatever the server answers. Return URLs are restricted to `/admin` paths. The admin portal needs HTTPS
  locally: `npm run start:https`.
- `/book` shows "booked" **only** from the server's 201/200 receipt, never from availability or OTP success.
  The verification token stays in memory, never in storage or URLs. Retries of a confirmation reuse the same
  `Idempotency-Key`; a new time gets a new key.
- Public SEO pages will use build-time prerendering when real public content arrives (DEC-010). Booking and
  admin stay client-side rendered.
- Locale: `ar-EG` provisionally, with Latin digits for phone numbers, times and booking references (DEC-012).
