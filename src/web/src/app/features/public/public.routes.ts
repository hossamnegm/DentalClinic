import { Routes } from '@angular/router';
import { PublicLayout } from '../../layouts/public-layout/public-layout';

/** Patient-facing site. Placeholder pages only; no booking logic is implemented yet. */
export const PUBLIC_ROUTES: Routes = [
  {
    path: '',
    component: PublicLayout,
    children: [
      {
        path: '',
        pathMatch: 'full',
        title: 'عيادة الأسنان',
        loadComponent: () => import('./home/home-page').then((m) => m.HomePage),
      },
      {
        path: 'book',
        title: 'حجز موعد | عيادة الأسنان',
        loadComponent: () => import('./booking/booking-page').then((m) => m.BookingPage),
      },
      {
        path: '**',
        title: 'الصفحة غير موجودة | عيادة الأسنان',
        loadComponent: () => import('../not-found/not-found-page').then((m) => m.NotFoundPage),
      },
    ],
  },
];
