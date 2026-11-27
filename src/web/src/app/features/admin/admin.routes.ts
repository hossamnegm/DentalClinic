import { Routes } from '@angular/router';
import { AdminLayout } from '../../layouts/admin-layout/admin-layout';
import { adminAuthGuard, adminLoginGuard } from './auth/admin-auth';

/**
 * Clinic administration portal (MVP-005, DEC-018). Everything except /admin/login is behind adminAuthGuard. The guard
 * is only a UX convenience: every /api/admin endpoint is authorized on the server (default-deny).
 */
export const ADMIN_ROUTES: Routes = [
  {
    path: 'login',
    title: 'تسجيل دخول الإدارة',
    canActivate: [adminLoginGuard],
    loadComponent: () => import('./login/admin-login-page').then((m) => m.AdminLoginPage),
  },
  {
    path: '',
    component: AdminLayout,
    canActivate: [adminAuthGuard],
    canActivateChild: [adminAuthGuard],
    children: [
      {
        path: '',
        pathMatch: 'full',
        title: 'لوحة الإدارة',
        loadComponent: () => import('./dashboard/admin-dashboard-page').then((m) => m.AdminDashboardPage),
      },
      {
        path: 'appointments',
        title: 'المواعيد',
        loadComponent: () => import('./appointments/admin-appointments-page').then((m) => m.AdminAppointmentsPage),
      },
      {
        path: 'doctors',
        title: 'الأطباء',
        loadComponent: () => import('./clinic/admin-doctors-page').then((m) => m.AdminDoctorsPage),
      },
      {
        path: 'doctors/:id/schedule',
        title: 'جدول الطبيب',
        loadComponent: () => import('./clinic/admin-doctor-schedule-page').then((m) => m.AdminDoctorSchedulePage),
      },
      {
        path: 'services',
        title: 'الخدمات',
        loadComponent: () => import('./clinic/admin-services-page').then((m) => m.AdminServicesPage),
      },
      {
        path: 'reports',
        title: 'التقارير',
        loadComponent: () => import('./reports/admin-reports-page').then((m) => m.AdminReportsPage),
      },
      {
        path: 'booking-settings',
        title: 'إعدادات الحجز',
        loadComponent: () => import('./settings/admin-booking-settings-page').then((m) => m.AdminBookingSettingsPage),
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
