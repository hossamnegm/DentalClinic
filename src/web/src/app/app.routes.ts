import { Routes } from '@angular/router';
import { SEO_DATA_KEY, PageSeo } from './core/seo/page-metadata';

/**
 * Top-level areas. Each area is lazy-loaded with its own layout and route table so the
 * patient-facing site and the admin portal stay independent bundles.
 */
export const routes: Routes = [
  {
    path: 'admin',
    // Search engines must not index anything under /admin (it is also never prerendered, app.routes.server.ts).
    data: { [SEO_DATA_KEY]: { noIndex: true } satisfies PageSeo },
    loadChildren: () => import('./features/admin/admin.routes').then((m) => m.ADMIN_ROUTES),
  },
  {
    path: '',
    loadChildren: () => import('./features/public/public.routes').then((m) => m.PUBLIC_ROUTES),
  },
];
