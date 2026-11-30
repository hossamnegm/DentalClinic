import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Title } from '@angular/platform-browser';
import { provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from './app.routes';
import { provideBrand } from './core/brand/provide-brand';
import { TEST_SESSION, navigateAs } from './testing/admin-testing';
import {
  FABRICATED_FACT_PATTERN,
  UNSUPPORTED_CLAIM_PATTERN,
  claimsRoundTheClockService,
  headingOutlineProblem,
} from './testing/page-checks';

/** Each route resolves to the right layout and page, with a branded title and a sound heading outline. */
describe('app routes', () => {
  const CLINIC = 'عيادة د/ أحمد هاشم للأسنان';
  let harness: RouterTestingHarness;

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [
        provideRouter(routes, withComponentInputBinding()),
        provideBrand(),
        provideHttpClient(),
        provideHttpClientTesting(),
      ],
    });
    harness = await RouterTestingHarness.create();
  });

  afterEach(() => {
    // Rendering a page only READS: public APIs, plus the admin session probe. Admin data is only ever requested
    // after the server confirmed a session (tested in features/admin/admin.spec.ts).
    const requests = TestBed.inject(HttpTestingController).match(() => true);
    for (const request of requests) {
      expect(request.request.method).toBe('GET');
      expect(request.request.url).toMatch(/^\/api\/(services|doctors|availability|booking\/capabilities|admin\/appointments|admin\/reports\/appointments)$/);
    }
  });

  const root = () => harness.fixture.nativeElement as HTMLElement;
  const query = (selector: string) => root().querySelector(selector);
  const title = () => TestBed.inject(Title).getTitle();

  it('renders the public home page inside the public layout', async () => {
    await harness.navigateByUrl('/');

    expect(query('dc-public-layout')).not.toBeNull();
    expect(query('dc-home-page h1')?.textContent?.trim()).toBe(CLINIC);
    expect(query('dc-public-layout header')?.textContent).toContain(CLINIC);
    expect(title()).toBe(CLINIC);
  });

  const pages: [string, string, string, string][] = [
    ['/doctor', 'dc-doctor-page', 'د. أحمد هاشم', 'الطبيب'],
    ['/services', 'dc-services-page', 'خدمات العيادة', 'خدمات العيادة'],
    ['/book', 'dc-booking-page', 'حجز موعد', 'حجز موعد'],
    ['/manage-booking', 'dc-manage-booking-page', 'إدارة الحجز', 'إدارة الحجز'],
    ['/contact', 'dc-contact-page', 'تواصل مع العيادة', 'تواصل معنا'],
    ['/privacy', 'dc-privacy-page', 'سياسة الخصوصية (مسودة)', 'سياسة الخصوصية (مسودة)'],
  ];
  for (const [url, selector, heading, pageTitle] of pages) {
    it(`renders ${url} inside the public layout with its own heading and title (deep link)`, async () => {
      await harness.navigateByUrl(url);

      expect(query('dc-public-layout')).not.toBeNull();
      expect(query(`${selector} h1`)?.textContent?.trim()).toBe(heading);
      expect(title()).toBe(`${pageTitle} | ${CLINIC}`);
    });
  }

  it('sends anonymous visitors of /admin to the admin login page, outside the admin layout', async () => {
    await navigateAs(harness, '/admin', null);

    expect(query('dc-admin-login-page h1')?.textContent).toContain('تسجيل دخول الإدارة');
    expect(query('dc-admin-layout')).toBeNull();
    expect(query('dc-public-layout')).toBeNull();
    expect(title()).toBe(`تسجيل دخول الإدارة | ${CLINIC}`);
  });

  it('renders the admin dashboard inside the admin layout only for a signed-in admin', async () => {
    await navigateAs(harness, '/admin', TEST_SESSION);

    expect(query('dc-admin-layout')).not.toBeNull();
    expect(query('dc-public-layout')).toBeNull();
    expect(query('dc-admin-dashboard-page h1')?.textContent).toContain('لوحة الإدارة');
    expect(title()).toBe(`لوحة الإدارة | ${CLINIC}`);
  });

  it('renders the not-found page for unknown public URLs with a link home', async () => {
    await harness.navigateByUrl('/no-such-page');

    expect(query('dc-not-found-page h1')?.textContent).toContain('الصفحة غير موجودة');
    expect(query('dc-not-found-page a')?.getAttribute('href')).toBe('/');
    expect(title()).toBe(`الصفحة غير موجودة | ${CLINIC}`);
  });

  it('keeps unknown admin URLs inside the admin layout with a link back to the dashboard', async () => {
    await navigateAs(harness, '/admin/no-such-page', TEST_SESSION);

    expect(query('dc-admin-layout')).not.toBeNull();
    expect(query('dc-not-found-page a')?.getAttribute('href')).toBe('/admin');
  });

  const everyPage = ['/', ...pages.map(([url]) => url), '/admin', '/admin/login', '/no-such-page', '/admin/no-such-page'];
  for (const url of everyPage) {
    it(`${url} has one h1, no skipped heading levels and no invented clinic facts or claims`, async () => {
      if (url.startsWith('/admin')) await navigateAs(harness, url, url === '/admin/no-such-page' ? TEST_SESSION : null);
      else await harness.navigateByUrl(url);

      const text = root().textContent ?? '';
      expect(headingOutlineProblem(root())).toBeNull();
      expect(text).not.toMatch(FABRICATED_FACT_PATTERN);
      expect(text).not.toMatch(UNSUPPORTED_CLAIM_PATTERN);
      expect(claimsRoundTheClockService(text)).toBe(false);
      expect(text).not.toContain('يُعلن قريبًا'); // approved facts are published, not "coming soon"
      expect(root().querySelector('img')).toBeNull(); // no photography is approved
      expect(document.documentElement.getAttribute('dir') ?? 'rtl').toBe('rtl');
    });
  }
});
