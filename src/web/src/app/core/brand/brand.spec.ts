import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Title } from '@angular/platform-browser';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../../app.routes';
import { BrandConfig, DEFAULT_BRAND, telUri } from './brand.config';
import { provideBrand } from './provide-brand';

describe('brand configuration', () => {
  it('ships the provisional name with no invented contact details', () => {
    expect(DEFAULT_BRAND.name).toBe('عيادة الأسنان');
    expect(DEFAULT_BRAND.phoneE164).toBeNull();
    expect(DEFAULT_BRAND.address).toBeNull();
  });

  it('builds tel: links only for E.164 numbers', () => {
    expect(telUri('+15550100123')).toBe('tel:+15550100123');
    expect(telUri(null)).toBeNull();
    expect(telUri('0100 000 0000')).toBeNull();
    expect(telUri('+0123456789')).toBeNull();
    expect(telUri('+١٢٣٤٥٦٧٨٩')).toBeNull(); // Arabic-Indic digits are not E.164 (DEC-012)
  });

  describe('when a different brand is configured', () => {
    // Test-only values: a fictional name and a number from a reserved fictional range.
    const custom: BrandConfig = {
      name: 'Test Clinic',
      description: 'Test description',
      phoneE164: '+15550100123',
      address: 'Test address',
    };
    let harness: RouterTestingHarness;

    beforeEach(async () => {
      TestBed.configureTestingModule({
        providers: [provideRouter(routes), provideBrand(custom), provideHttpClient(), provideHttpClientTesting()],
      });
      harness = await RouterTestingHarness.create();
    });

    const root = () => harness.fixture.nativeElement as HTMLElement;

    it('re-brands the header, footer, titles and logo without page changes', async () => {
      await harness.navigateByUrl('/book');

      expect(root().querySelector('header')?.textContent).toContain('Test Clinic');
      expect(root().querySelector('footer')?.textContent).toContain('Test Clinic');
      expect(root().textContent).not.toContain('عيادة الأسنان');
      expect(TestBed.inject(Title).getTitle()).toBe('حجز موعد | Test Clinic');
    });

    it('shows the configured phone left-to-right with a tel: link and the address on the home page', async () => {
      await harness.navigateByUrl('/');

      const phoneLinks = [...root().querySelectorAll<HTMLAnchorElement>('a[href^="tel:"]')];
      expect(phoneLinks.length).toBeGreaterThan(0);
      for (const link of phoneLinks) {
        expect(link.getAttribute('href')).toBe('tel:+15550100123');
        const number = link.classList.contains('dc-ltr') ? link : link.querySelector('.dc-ltr');
        expect(number?.textContent?.trim()).toBe('+15550100123');
      }
      expect(root().querySelector('#clinic-info')?.textContent).toContain('Test address');
    });
  });

  describe('with the default (provisional) brand', () => {
    it('shows "coming soon" instead of contact details and renders no tel: links', async () => {
      TestBed.configureTestingModule({
        providers: [provideRouter(routes), provideBrand(), provideHttpClient(), provideHttpClientTesting()],
      });
      const harness = await RouterTestingHarness.create();
      await harness.navigateByUrl('/');
      const root = harness.fixture.nativeElement as HTMLElement;

      expect(root.querySelector('a[href^="tel:"]')).toBeNull();
      expect(root.querySelector('#clinic-info')?.textContent).toContain('يُعلن قريبًا');
    });
  });
});
