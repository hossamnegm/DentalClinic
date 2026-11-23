import { Routes } from '@angular/router';

/**
 * Top-level areas. Each area is lazy-loaded with its own layout and route table so the
 * patient-facing site and the admin portal stay independent bundles.
 */
export const routes: Routes = [
  {
    path: 'admin',
    loadChildren: () => import('./features/admin/admin.routes').then((m) => m.ADMIN_ROUTES),
  },
  {
    path: '',
    loadChildren: () => import('./features/public/public.routes').then((m) => m.PUBLIC_ROUTES),
  },
];
