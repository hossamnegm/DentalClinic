import { Routes } from '@angular/router';
import { AdminLayout } from '../../layouts/admin-layout/admin-layout';

/**
 * Clinic administration portal. Placeholder pages only.
 * Admin authentication/authorization (DEC-007) is not implemented yet: add a route guard here
 * before any admin page loads real data.
 */
export const ADMIN_ROUTES: Routes = [
  {
    path: '',
    component: AdminLayout,
    children: [
      {
        path: '',
        pathMatch: 'full',
        title: 'لوحة الإدارة',
        loadComponent: () => import('./dashboard/admin-dashboard-page').then((m) => m.AdminDashboardPage),
      },
      {
        path: '**',
        title: 'الصفحة غير موجودة',
        data: { backLink: '/admin', backLabel: 'العودة إلى لوحة الإدارة' },
        loadComponent: () => import('../not-found/not-found-page').then((m) => m.NotFoundPage),
      },
    ],
  },
];
