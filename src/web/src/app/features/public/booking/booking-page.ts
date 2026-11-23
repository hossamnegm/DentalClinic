import { ChangeDetectionStrategy, Component } from '@angular/core';

/**
 * Route placeholder for the patient booking flow.
 * Intentionally empty: services, availability, OTP and booking are delivered by later issues.
 */
@Component({
  selector: 'dc-booking-page',
  template: `
    <h1>حجز موعد</h1>
    <p>خدمة الحجز الإلكتروني قيد الإعداد وستتوفر قريبًا.</p>
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BookingPage {}
