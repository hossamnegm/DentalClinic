import { Routes } from '@angular/router';
import { PublicLayout } from '../../layouts/public-layout/public-layout';

/**
 * Patient-facing site. No booking logic is implemented yet.
 * Route titles name the page only; BrandTitleStrategy appends the clinic name.
 */
export const PUBLIC_ROUTES: Routes = [
  {
    path: '',
    component: PublicLayout,
    children: [
      {
        path: '',
        pathMatch: 'full',
        loadComponent: () => import('./home/home-page').then((m) => m.HomePage),
      },
      {
        path: 'book',
        title: 'حجز موعد',
        loadComponent: () => import('./booking/booking-page').then((m) => m.BookingPage),
      },
      {
        // MVP-009: one verified booking; reference and phone never appear in the URL.
        path: 'manage-booking',
        title: 'إدارة الحجز',
        loadComponent: () => import('./manage-booking/manage-booking-page').then((m) => m.ManageBookingPage),
      },
      {
        path: '**',
        title: 'الصفحة غير موجودة',
        loadComponent: () => import('../not-found/not-found-page').then((m) => m.NotFoundPage),
      },
    ],
  },
];
