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
