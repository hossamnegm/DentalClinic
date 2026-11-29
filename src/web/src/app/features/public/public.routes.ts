import { Routes } from '@angular/router';
import { SEO_DATA_KEY } from '../../core/seo/page-metadata';
import { PublicLayout } from '../../layouts/public-layout/public-layout';
import { PUBLIC_SEO } from './public-seo';

/**
 * Patient-facing site. Route titles name the page only; BrandTitleStrategy appends the clinic name.
 * A new route also needs a rendering decision in app.routes.server.ts (a test enforces it).
 */
export const PUBLIC_ROUTES: Routes = [
  {
    path: '',
    component: PublicLayout,
    children: [
      {
        path: '',
        pathMatch: 'full',
        data: { [SEO_DATA_KEY]: PUBLIC_SEO.home },
        loadComponent: () => import('./home/home-page').then((m) => m.HomePage),
      },
      {
        path: 'doctor',
        title: 'الطبيب',
        data: { [SEO_DATA_KEY]: PUBLIC_SEO.doctor },
        loadComponent: () => import('./doctor/doctor-page').then((m) => m.DoctorPage),
      },
      {
        path: 'services',
        title: 'خدمات العيادة',
        data: { [SEO_DATA_KEY]: PUBLIC_SEO.services },
        loadComponent: () => import('./services/services-page').then((m) => m.ServicesPage),
      },
      {
        path: 'book',
        title: 'حجز موعد',
        data: { [SEO_DATA_KEY]: PUBLIC_SEO.book },
        loadComponent: () => import('./booking/booking-page').then((m) => m.BookingPage),
      },
      {
        // MVP-009: one verified booking; reference and phone never appear in the URL.
        path: 'manage-booking',
        title: 'إدارة الحجز',
        data: { [SEO_DATA_KEY]: PUBLIC_SEO.manageBooking },
        loadComponent: () => import('./manage-booking/manage-booking-page').then((m) => m.ManageBookingPage),
      },
      {
        path: 'contact',
        title: 'تواصل معنا',
        data: { [SEO_DATA_KEY]: PUBLIC_SEO.contact },
        loadComponent: () => import('./contact/contact-page').then((m) => m.ContactPage),
      },
      {
        path: 'privacy',
        title: 'سياسة الخصوصية (مسودة)',
        data: { [SEO_DATA_KEY]: PUBLIC_SEO.privacy },
        loadComponent: () => import('./privacy/privacy-page').then((m) => m.PrivacyPage),
      },
      {
        path: '**',
        title: 'الصفحة غير موجودة',
        data: { [SEO_DATA_KEY]: PUBLIC_SEO.notFound },
        loadComponent: () => import('../not-found/not-found-page').then((m) => m.NotFoundPage),
      },
    ],
  },
];
