import { Routes } from '@angular/router';
import { AdminLayout } from '../../layouts/admin-layout/admin-layout';
import { adminAuthGuard, adminLoginGuard, adminPermissionGuard } from './auth/admin-auth';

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
        canActivate: [adminPermissionGuard],
        data: { permission: 'appointments.read' },
        loadComponent: () => import('./appointments/admin-appointments-page').then((m) => m.AdminAppointmentsPage),
      },
      {
        path: 'patients',
        title: 'سجلات المرضى',
        canActivate: [adminPermissionGuard],
        data: { permission: 'patients.read' },
        loadComponent: () => import('./patients/admin-patients-page').then((m) => m.AdminPatientsPage),
      },
      // EDHR-002C directory (nonclinical). Each route needs its own permission; the server refuses regardless.
      {
        path: 'patients/directory',
        title: 'دليل المرضى',
        canActivate: [adminPermissionGuard],
        data: { permission: 'patients.read' },
        loadComponent: () => import('./patients/admin-patient-directory-page').then((m) => m.AdminPatientDirectoryPage),
      },
      {
        path: 'patients/new',
        title: 'تسجيل مريض جديد',
        canActivate: [adminPermissionGuard],
        data: { permission: 'patients.write' },
        loadComponent: () => import('./patients/admin-patient-register-page').then((m) => m.AdminPatientRegisterPage),
      },
      {
        path: 'patients/merge',
        title: 'دمج سجلين',
        canActivate: [adminPermissionGuard],
        data: { permission: 'patients.merge' },
        loadComponent: () => import('./patients/admin-patient-merge-page').then((m) => m.AdminPatientMergePage),
      },
      {
        path: 'patients/record/:id',
        title: 'ملف المريض',
        canActivate: [adminPermissionGuard],
        data: { permission: 'patients.read' },
        loadComponent: () => import('./patients/admin-patient-profile-page').then((m) => m.AdminPatientProfilePage),
      },
      {
        path: 'patient-reviews',
        title: 'مراجعة سجلات المرضى',
        canActivate: [adminPermissionGuard],
        data: { permission: 'patients.identity.verify' },
        loadComponent: () => import('./patients/admin-patient-reviews-page').then((m) => m.AdminPatientReviewsPage),
      },
      {
        path: 'doctors',
        title: 'الأطباء',
        canActivate: [adminPermissionGuard],
        data: { permission: 'clinic.configure' },
        loadComponent: () => import('./clinic/admin-doctors-page').then((m) => m.AdminDoctorsPage),
      },
      {
        path: 'doctors/:id/schedule',
        title: 'جدول الطبيب',
        canActivate: [adminPermissionGuard],
        data: { permission: 'clinic.configure' },
        loadComponent: () => import('./clinic/admin-doctor-schedule-page').then((m) => m.AdminDoctorSchedulePage),
      },
      {
        path: 'services',
        title: 'الخدمات',
        canActivate: [adminPermissionGuard],
        data: { permission: 'clinic.configure' },
        loadComponent: () => import('./clinic/admin-services-page').then((m) => m.AdminServicesPage),
      },
      {
        path: 'reports',
        title: 'التقارير',
        canActivate: [adminPermissionGuard],
        data: { permission: 'reports.read' },
        loadComponent: () => import('./reports/admin-reports-page').then((m) => m.AdminReportsPage),
      },
      {
        path: 'booking-settings',
        title: 'إعدادات الحجز',
        canActivate: [adminPermissionGuard],
        data: { permission: 'booking.configure' },
        loadComponent: () => import('./settings/admin-booking-settings-page').then((m) => m.AdminBookingSettingsPage),
      },
      {
        path: 'audit',
        title: 'سجل التدقيق',
        canActivate: [adminPermissionGuard],
        data: { permission: 'audit.read' },
        loadComponent: () => import('./audit/admin-audit-page').then((m) => m.AdminAuditPage),
      },
      {
        path: 'forbidden',
        title: 'لا تملك صلاحية',
        loadComponent: () => import('./forbidden/admin-forbidden-page').then((m) => m.AdminForbiddenPage),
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
