import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../../app.routes';
import { provideBrand } from '../../core/brand/provide-brand';

/** Home page presentation. The /book flow is covered by booking/booking-page.spec.ts. */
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

    it('points the main call to action at the booking page and says confirmation is not live yet', () => {
      const home = page('dc-home-page');
      const cta = home.querySelector('.hero .dc-btn--primary');
      expect(cta?.getAttribute('href')).toBe('/book');
      expect(home.querySelector('.hero')?.textContent).toContain('تأكيد الحجز الإلكتروني قيد الإعداد');
    });

    it('explains the four booking steps in order', () => {
      const steps = [...page('#how-it-works').querySelectorAll('ol > li h3')].map((h) => h.textContent?.trim());
      expect(steps).toEqual(['اختر الخدمة', 'اختر الموعد', 'أكّد رقم هاتفك', 'استلم رقم الحجز']);
    });

    it('keeps the decorative hero illustration out of the accessibility tree', () => {
      expect(page('.hero__visual').getAttribute('aria-hidden')).toBe('true');
    });
  });
});
