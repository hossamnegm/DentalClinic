import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../../app.routes';
import { provideBrand } from '../../core/brand/provide-brand';

/** Booking is not implemented yet: the pages must not pretend otherwise. */
describe('public pages', () => {
  let harness: RouterTestingHarness;

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [provideRouter(routes), provideBrand(), provideHttpClient(), provideHttpClientTesting()],
    });
    harness = await RouterTestingHarness.create();
  });

  const page = (selector: string) => (harness.fixture.nativeElement as HTMLElement).querySelector(selector)!;

  describe('home', () => {
    beforeEach(async () => {
      await harness.navigateByUrl('/');
    });

    it('points the main call to action at the booking page and says booking is not live yet', () => {
      const home = page('dc-home-page');
      const cta = home.querySelector('.hero .dc-btn--primary');
      expect(cta?.getAttribute('href')).toBe('/book');
      expect(home.querySelector('.hero')?.textContent).toContain('الحجز الإلكتروني قيد الإعداد');
    });

    it('explains the four booking steps in order', () => {
      const steps = [...page('#how-it-works').querySelectorAll('ol > li h3')].map((h) => h.textContent?.trim());
      expect(steps).toEqual(['اختر الخدمة', 'اختر الموعد', 'أكّد رقم هاتفك', 'استلم رقم الحجز']);
    });

    it('keeps the decorative hero illustration out of the accessibility tree', () => {
      expect(page('.hero__visual').getAttribute('aria-hidden')).toBe('true');
    });
  });

  describe('booking', () => {
    beforeEach(async () => {
      await harness.navigateByUrl('/book');
    });

    it('states clearly that online booking is not available yet', () => {
      const text = page('dc-booking-page').textContent ?? '';
      expect(text).toContain('غير متاح بعد');
      expect(text).toContain('لا يمكن تسجيل أي موعد من هذه الصفحة');
    });

    it('has no form, and every control in the preview is disabled', () => {
      const booking = page('dc-booking-page');
      expect(booking.querySelector('form')).toBeNull();

      const fieldset = booking.querySelector('fieldset')!;
      expect(fieldset.disabled).toBe(true);
      const controls = [...booking.querySelectorAll<HTMLInputElement | HTMLSelectElement | HTMLButtonElement>('input, select, button')];
      expect(controls.length).toBe(4);
      for (const control of controls) {
        expect(control.matches(':disabled')).toBe(true);
      }
    });

    it('labels every preview control and keeps the phone field left-to-right', () => {
      const booking = page('dc-booking-page');
      for (const control of booking.querySelectorAll('input, select')) {
        expect(booking.querySelector(`label[for="${control.id}"]`)).not.toBeNull();
      }
      const phone = booking.querySelector<HTMLInputElement>('input[type="tel"]')!;
      expect(phone.classList).toContain('dc-ltr');
    });

    it('links back to home in a breadcrumb that marks the current page', () => {
      const crumb = page('nav[aria-label="مسار التنقل"]');
      expect(crumb.querySelector('a')?.getAttribute('href')).toBe('/');
      expect(crumb.querySelector('[aria-current="page"]')?.textContent).toContain('حجز موعد');
    });
  });
});
