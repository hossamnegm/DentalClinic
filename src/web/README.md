# DentalClinic web (Angular)

Patient-facing site (`/`) and admin portal (`/admin`) in one Angular workspace. See the repository
[README](../../README.md) for setup and commands.

```
src/app/
  app.routes.ts            top-level areas, each lazy-loaded
  layouts/                 public-layout, admin-layout (shells)
  features/public/         patient-facing pages + public.routes.ts
  features/admin/          admin pages + admin.routes.ts
  features/not-found/
```

Conventions: standalone components, OnPush, zoneless; Arabic RTL by default (`index.html`); style with CSS
logical properties (`margin-inline-start`, not `margin-left`) and mobile-first `min-width` media queries.

Guardrails:
- `/admin` is a data-free placeholder. Never load admin data or call admin endpoints from it until backend
  authorization **and** a frontend route guard exist (docs/DECISIONS.md DEC-007).
- Public SEO pages will use build-time prerendering when real public content arrives (DEC-010). Booking and
  admin stay client-side rendered.
- Locale: `ar-EG` provisionally, with Latin digits for phone numbers, times and booking references (DEC-012).
