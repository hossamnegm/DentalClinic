import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Title } from '@angular/platform-browser';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../../app.routes';
import { answerPublicRequests, settle } from '../../testing/public-testing';
import { BrandConfig, DEFAULT_BRAND, telUri } from './brand.config';
import { provideBrand } from './provide-brand';

describe('brand configuration', () => {
  it('builds tel: links only for E.164 numbers', () => {
    expect(telUri('+15550100123')).toBe('tel:+15550100123');
    expect(telUri(null)).toBeNull();
    expect(telUri('0100 000 0000')).toBeNull();
    expect(telUri('+0123456789')).toBeNull();
    expect(telUri('+١٢٣٤٥٦٧٨٩')).toBeNull(); // Arabic-Indic digits are not E.164 (DEC-012)
  });

  describe('when a different brand is configured', () => {
    // Test-only values: a fictional clinic and numbers from a reserved fictional range.
    const custom: BrandConfig = {
      name: 'Test Clinic',
      nameEn: 'Test Clinic EN',
      description: 'Test description',
      doctor: { name: 'Dr Test', qualification: 'Test qualification' },
      phones: {
        booking: { number: '0550100001', e164: '+15550100001' },
        emergency: { number: '0550100002', e164: '+15550100002' },
      },
      address: 'Test address',
      mapUrl: 'https://maps.example.test/clinic',
      openingHours: {
        timeZone: 'Etc/UTC',
        timeZoneLabel: 'Test time zone',
        week: [
          { weekdays: [1, 2, 3], open: { from: '09:00', to: '13:30' } },
          { weekdays: [0, 4, 5, 6], open: null },
        ],
      },
    };
    const approved = [
      DEFAULT_BRAND.name,
      DEFAULT_BRAND.nameEn,
      DEFAULT_BRAND.doctor.name,
      DEFAULT_BRAND.doctor.qualification,
      DEFAULT_BRAND.phones.booking.number,
      DEFAULT_BRAND.phones.emergency.number,
      DEFAULT_BRAND.address,
      DEFAULT_BRAND.mapUrl,
      'المنوفية',
    ];
    let harness: RouterTestingHarness;

    beforeEach(async () => {
      TestBed.configureTestingModule({
        providers: [provideRouter(routes), provideBrand(custom), provideHttpClient(), provideHttpClientTesting()],
      });
      harness = await RouterTestingHarness.create();
    });

    afterEach(() => TestBed.inject(HttpTestingController).match(() => true));

    const root = () => harness.fixture.nativeElement as HTMLElement;

    for (const url of ['/', '/doctor', '/services', '/book', '/manage-booking', '/contact', '/privacy']) {
      it(`${url} shows only the configured identity: no approved fact is hard-coded in a page`, async () => {
        await harness.navigateByUrl(url);
        await answerPublicRequests();
        await settle();

        const html = root().innerHTML;
        for (const fact of approved) expect(html, fact).not.toContain(fact);
        expect(root().querySelector('header')?.textContent).toContain('Test Clinic');
        expect(root().querySelector('footer')?.textContent).toContain('Test Clinic');
        expect(TestBed.inject(Title).getTitle()).toContain('Test Clinic');

        const phones = [...root().querySelectorAll<HTMLAnchorElement>('a[href^="tel:"]')];
        expect(phones.length).toBeGreaterThan(0);
        for (const link of phones) {
          expect(['tel:+15550100001', 'tel:+15550100002']).toContain(link.getAttribute('href'));
          // Numbers are shown left-to-right (DEC-012), as the configured local form.
          expect(['0550100001', '0550100002']).toContain(link.querySelector('.dc-ltr')?.textContent?.trim());
        }
      });
    }

    it('shows the configured address, map, hours and doctor on the contact and doctor pages', async () => {
      await harness.navigateByUrl('/contact');
      await answerPublicRequests();
      expect(root().querySelector('main address')?.textContent).toContain('Test address');
      expect(root().querySelector('main a.map')?.getAttribute('href')).toBe('https://maps.example.test/clinic');
      expect(root().querySelector('.hours')?.textContent).toContain('من الاثنين إلى الأربعاء');
      expect(root().querySelector('.hours')?.textContent).toContain('1:30');
      expect(root().textContent).toContain('Test time zone');

      await harness.navigateByUrl('/doctor');
      await answerPublicRequests();
      expect(root().querySelector('main h1')?.textContent).toContain('Dr Test');
      expect(root().querySelector('main')?.textContent).toContain('Test qualification');
    });
  });
});
