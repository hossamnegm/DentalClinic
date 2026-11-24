import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Title } from '@angular/platform-browser';
import { provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from './app.routes';
import { provideBrand } from './core/brand/provide-brand';
import { FABRICATED_FACT_PATTERN, headingOutlineProblem } from './testing/page-checks';

/** Each route resolves to the right layout and page, with a branded title and a sound heading outline. */
describe('app routes', () => {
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
    // Rendering a page only READS public APIs: no writes, no booking request, no admin data.
    const requests = TestBed.inject(HttpTestingController).match(() => true);
    for (const request of requests) {
      expect(request.request.method).toBe('GET');
      expect(request.request.url).toMatch(/^\/api\/(services|doctors|availability|booking\/capabilities)$/);
    }
    expect(requests.every((r) => !r.request.url.includes('/admin'))).toBe(true);
  });

  const root = () => harness.fixture.nativeElement as HTMLElement;
  const query = (selector: string) => root().querySelector(selector);
  const title = () => TestBed.inject(Title).getTitle();

  it('renders the public home page inside the public layout', async () => {
    await harness.navigateByUrl('/');

    expect(query('dc-public-layout')).not.toBeNull();
    expect(query('dc-home-page h1')?.textContent).toContain('رعاية أسنانك');
    expect(query('dc-public-layout header')?.textContent).toContain('عيادة الأسنان');
    expect(title()).toBe('عيادة الأسنان');
  });

  it('renders the booking page inside the public layout', async () => {
    await harness.navigateByUrl('/book');

    expect(query('dc-public-layout')).not.toBeNull();
    expect(query('dc-booking-page h1')?.textContent).toContain('حجز موعد');
    expect(title()).toBe('حجز موعد | عيادة الأسنان');
  });

  it('renders the admin dashboard inside the admin layout only', async () => {
    await harness.navigateByUrl('/admin');

    expect(query('dc-admin-layout')).not.toBeNull();
    expect(query('dc-public-layout')).toBeNull();
    expect(query('dc-admin-dashboard-page h1')?.textContent).toContain('لوحة الإدارة');
    expect(title()).toBe('لوحة الإدارة | عيادة الأسنان');
  });

  it('renders the not-found page for unknown public URLs with a link home', async () => {
    await harness.navigateByUrl('/no-such-page');

    expect(query('dc-not-found-page h1')?.textContent).toContain('الصفحة غير موجودة');
    expect(query('dc-not-found-page a')?.getAttribute('href')).toBe('/');
    expect(title()).toBe('الصفحة غير موجودة | عيادة الأسنان');
  });

  it('keeps unknown admin URLs inside the admin layout with a link back to the dashboard', async () => {
    await harness.navigateByUrl('/admin/no-such-page');

    expect(query('dc-admin-layout')).not.toBeNull();
    expect(query('dc-not-found-page a')?.getAttribute('href')).toBe('/admin');
  });

  for (const url of ['/', '/book', '/admin', '/no-such-page', '/admin/no-such-page']) {
    it(`${url} has one h1, no skipped heading levels and no invented clinic facts`, async () => {
      await harness.navigateByUrl(url);

      expect(headingOutlineProblem(root())).toBeNull();
      expect(root().textContent ?? '').not.toMatch(FABRICATED_FACT_PATTERN);
      expect(document.documentElement.getAttribute('dir') ?? 'rtl').toBe('rtl');
    });
  }
});
