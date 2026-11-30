# DentalClinic web (Angular)

Patient-facing site (home, doctor, services, booking, booking management, contact, privacy) and admin portal
(`/admin`) in one Angular workspace. See the repository [README](../../README.md) for setup and commands.

```
src/
  styles.scss                  global entry point (imports src/styles/*)
  styles/_tokens.scss          design tokens: brand palette + semantic tokens (the one place to re-skin)
  styles/_base.scss            element defaults, focus ring, reduced motion
  styles/_layout.scss          container, section, skip link, utilities
  styles/_components.scss      buttons, links, badges, cards, notices, form controls
main.server.ts                 build-time prerendering only (no server at runtime)
app/
  app.routes.ts                top-level areas, each lazy-loaded
  app.routes.server.ts         which routes are prerendered and which are browser-only
  core/brand/                  approved clinic identity (BrandConfig), opening-hours wording, branded titles
  core/seo/                    per-route description, social and robots tags
  shared/ui/                   brand-mark, brand-logo, call-link, contact-phones, map-link, icon, section-heading, empty-state
  layouts/                     public-layout, admin-layout (shells)
  features/public/             home, doctor, services, contact, privacy, booking, manage-booking, shared blocks
  features/admin/              auth (session service, interceptor, guards), login, dashboard, appointments, clinic, reports, settings + admin.routes.ts
  features/not-found/
  testing/                     shared test helpers
scripts/check-contrast.mjs     WCAG contrast check of the token palette (npm run check:contrast)
scripts/check-prerender.mjs    checks of the built static pages (npm run check:prerender)
public/favicon.svg             favicon (copy of the provisional brand mark)
```

Conventions: standalone components, OnPush, zoneless; Arabic RTL by default (`index.html`); style with CSS
logical properties (`margin-inline-start`, not `margin-left`) and mobile-first `min-width` media queries.

## Design system

The clinic identity and contact facts are the approved ones in
[docs/CLINIC_PROFILE.md](../../docs/CLINIC_PROFILE.md) (MVP-016, DEC-028). The **logo mark and colour palette are
still provisional** (Issue #7) and are not presented as the clinic's final brand. Nothing in the UI states facts that
are not approved (no prices, reviews, specialties, experience, photos or promises).

### Identity and re-branding: where to change what

| What | Where | Notes |
| --- | --- | --- |
| Name, description, doctor, qualification | `src/app/core/brand/brand.config.ts` (`DEFAULT_BRAND`) | Change `docs/CLINIC_PROFILE.md` first; `clinic-profile.spec.ts` keeps both identical. Used by header, footer, logo, titles, metadata and pages. |
| Phone numbers | same file: `phones.booking`, `phones.emergency` | The local form is shown LTR with Latin digits; the E.164 form is the `tel:` link (DEC-012). |
| Address, map link, normal week | same file: `address`, `mapUrl`, `openingHours` | The map is only linked. Real slot availability always comes from the API. |
| Colours | `src/styles/_tokens.scss`, section 1 (brand primitives) | Pages and components use only semantic tokens. Run `npm run check:contrast` after any change. |
| Logo mark | `src/app/shared/ui/brand-mark/brand-mark.ts` and `public/favicon.svg` | Provisional. Keep a square `viewBox`. Colours come from `--dc-brand-mark-*` tokens. |
| Pre-boot title and metadata, browser theme colour | `src/index.html` | Must repeat `DEFAULT_BRAND` name and description (tested). |
| Font | `--dc-font-sans` in `_tokens.scss` | System fonts today (no download, no font CDN). To self-host a licensed font, add `@font-face` there. |

Services, doctors and bookable times are **not** configuration: `/services` and `/book` read the public API.
Any identity change needs a rebuild and redeploy (the static pages are prerendered), but no page or component change.
`src/app/core/brand/brand.spec.ts` proves this by rendering every public page with a different `BrandConfig`.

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
| `<dc-brand-mark>`, `<dc-brand-logo>` | Logo mark and logo lockup (mark + name + optional caption). With a caption, phones show only the mark and caption. |
| `<dc-call-link>` | "Call the clinic" on the booking number, as a button or a text link: the fallback whenever something cannot be done online. |
| `<dc-contact-phones>`, `<dc-map-link>` | Both labelled numbers (with the not-24-hours note) and the safe external map link; `inverse` for dark surfaces. |
| `<dc-clinic-info>`, `<dc-booking-cta>`, `<dc-page-header>` | Public blocks (`features/public/shared`): address/phones/hours cards, the honest booking call to action, breadcrumb + h1. |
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
| `/` | Home: clinic name, doctor, booking state and phone, address/map/phones/hours, doctor and services links, booking steps |
| `/doctor` | The doctor: approved name and qualification only |
| `/services` | Active services from `GET /api/services` (doctor names from `GET /api/doctors`): name, duration, doctor. Loading, empty (not provisioned) and error states offer the phone; there is no built-in list |
| `/contact` | Address, map link, both numbers, normal week; no form |
| `/privacy` | Privacy notice **draft** (owner and legal approval pending) |
| `/manage-booking` | Reference + phone + OTP → that booking only → optional cancellation (DEC-022); phone fallback |
| `/book` | Service → doctor → day → time, then (only when `GET /api/booking/capabilities` says `onlineBooking`) name + E.164 phone → OTP code → **Confirm** (`POST /api/appointments` with an `Idempotency-Key`) → the server's receipt with the booking reference. With online booking off, confirmation is disabled, no patient data is requested and the booking phone is offered. See the root README, "Trying a real booking locally". |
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
- Pages that are prerendered must request API data only in the browser (`isPlatformBrowser`), so nothing live is
  baked into HTML. Booking, booking management and admin are never prerendered.
- Locale: `ar-EG` provisionally, with Latin digits for phone numbers, times and booking references (DEC-012).

## Prerendering and hosting

`npm run build` writes static files only (`outputMode: "static"`, DEC-010 and DEC-028); no Node server runs in
production. Output in `dist/dentalclinic-web/browser/`:

| File | Served for |
| --- | --- |
| `index.html`, `doctor/`, `services/`, `contact/`, `privacy/` `index.html` | The prerendered pages, with their own title, description and heading |
| `index.csr.html` | Every other path: `/book`, `/manage-booking`, `/admin/**` and unknown URLs |

**Hosting prerequisite (not chosen yet):**
- fall back to `index.csr.html`, **not** `index.html`, for paths without a file (otherwise `/book` would first show the
  home page);
- serve `/api` from the same origin (DEC-018);
- send `X-Robots-Tag: noindex` for `/admin` and `/manage-booking`: the shell gets its robots tag only once the app
  runs;
- expect unknown URLs to answer 200 with the app's not-found page.

No canonical URL, sitemap, `robots.txt`, share image or structured data exists yet: they need an approved domain and
content. Run `npm run check:prerender` after a build to verify the static pages. A new public route needs a render mode
in `app.routes.server.ts` (a test enforces it).
