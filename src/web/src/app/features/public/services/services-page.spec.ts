import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { PLATFORM_ID } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import profile from '../../../../../../../docs/CLINIC_PROFILE.md' with { loader: 'text' };
import { routes } from '../../../app.routes';
import { provideBrand } from '../../../core/brand/provide-brand';
import { FABRICATED_FACT_PATTERN, headingOutlineProblem } from '../../../testing/page-checks';
import { settle } from '../../../testing/public-testing';

/** /services shows exactly the public catalog API, never a built-in list, and never price or buffer. */
describe('services page', () => {
  // The approved catalog rows of the canonical profile: none may appear unless the API returns them.
  const approvedNames = [...profile.matchAll(/^\| \d \| ([^|]+) \| \d+ \| \d+ \| NULL \|/gm)].map((m) => m[1].trim());
  let harness: RouterTestingHarness | undefined;
  const http = () => TestBed.inject(HttpTestingController);
  const root = () => harness!.routeNativeElement as HTMLElement;
  const page = () => root().querySelector('dc-services-page') as HTMLElement;
  const text = () => page().textContent ?? '';
  const names = () => [...page().querySelectorAll('.service h2')].map((h) => h.textContent?.trim());

  async function setUp(platform: 'browser' | 'server' = 'browser'): Promise<void> {
    TestBed.configureTestingModule({
      providers: [
        provideRouter(routes),
        provideBrand(),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: PLATFORM_ID, useValue: platform },
      ],
    });
    harness = await RouterTestingHarness.create();
    await harness.navigateByUrl('/services');
    await settle();
  }

  async function answerCatalog(services: unknown, doctors: unknown = { items: [{ id: 'd-1', name: 'د. أحمد هاشم' }] }): Promise<void> {
    http().expectOne('/api/services').flush(services as object);
    http().expectOne('/api/doctors').flush(doctors as object);
    await settle();
  }

  afterEach(() => {
    if (!harness) return; // the test did not render a page
    expect(http().match((r) => r.method !== 'GET')).toEqual([]);
    http().match(() => true);
    harness = undefined;
  });

  it('knows the eight approved service names it must never hard-code', () => {
    expect(approvedNames.length).toBe(8);
  });

  it('shows a loading state, with the phone, before the catalog arrives', async () => {
    await setUp();

    expect(page().querySelector('.dc-skeleton')).not.toBeNull();
    expect(text()).toContain('جارٍ تحميل قائمة الخدمات');
    expect(names()).toEqual([]);
    expect(page().querySelector('a[href="tel:+201016033698"]')).not.toBeNull();
    expect(page().querySelector('a[href="/book"]')).not.toBeNull();
  });

  it('lists exactly the API services with their durations and doctor, never price or buffer', async () => {
    await setUp();
    await answerCatalog({
      items: [
        // Extra members a response must never be able to publish.
        { id: 's-1', name: 'Checkup', durationMinutes: 30, doctorIds: ['d-1'], price: 750, currency: 'EGP', bufferMinutes: 13 },
        { id: 's-2', name: 'Cleaning', durationMinutes: 45, doctorIds: ['d-1', 'd-2'] },
        { id: 's-3', name: 'Short visit', durationMinutes: 5, doctorIds: [] },
      ],
    }, { items: [{ id: 'd-1', name: 'د. أحمد هاشم' }, { id: 'd-2', name: 'Doctor Two' }] });

    expect(names()).toEqual(['Checkup', 'Cleaning', 'Short visit']);
    expect(text()).toContain('30 دقيقة');
    expect(text()).toContain('45 دقيقة');
    expect(text()).toContain('5 دقائق');
    expect(text()).not.toMatch(/750|13 |EGP/);
    expect(text()).not.toMatch(FABRICATED_FACT_PATTERN);

    const cards = [...page().querySelectorAll('.service')];
    // The approved doctor links to the doctor page; other doctors are named only.
    expect(cards[0].querySelector('a[href="/doctor"]')?.textContent).toBe('د. أحمد هاشم');
    expect(cards[1].textContent).toContain('Doctor Two');
    expect(cards[1].querySelectorAll('a[href="/doctor"]').length).toBe(1);
    expect(cards[2].textContent).not.toContain('الطبيب');

    expect(headingOutlineProblem(root().parentElement!)).toBeNull();
    expect(page().querySelector('[aria-live="polite"]')?.textContent).toContain('3');
  });

  it('shows the server answer about online booking next to the catalog', async () => {
    await setUp();
    await answerCatalog({ items: [{ id: 's-1', name: 'Checkup', durationMinutes: 30, doctorIds: ['d-1'] }] });
    http().expectOne('/api/booking/capabilities').flush({ onlineBooking: false });
    await settle();

    expect(page().querySelector('[role="status"]')?.textContent).toContain('غير متاح حاليًا');
    expect(page().querySelector('.booking a[href="/book"]')).not.toBeNull();
  });

  it('shows an honest empty state, not the approved list, before the clinic data is provisioned', async () => {
    await setUp();
    await answerCatalog({ items: [] }, { items: [] });

    expect(text()).toContain('لا تتوفر قائمة الخدمات حاليًا');
    expect(page().querySelector('dc-empty-state a[href="tel:+201016033698"]')).not.toBeNull();
    expect(page().querySelector('.booking')).toBeNull(); // nothing is offered for booking
    expect(page().querySelector('.service')).toBeNull();
    for (const name of approvedNames) expect(text()).not.toContain(name);
    expect(headingOutlineProblem(root().parentElement!)).toBeNull();
  });

  it('reports a failed request with a retry and the phone, then shows the catalog', async () => {
    await setUp();
    http().expectOne('/api/services').flush({ code: 'database.unavailable' }, { status: 503, statusText: 'Service Unavailable' });
    http().expectOne('/api/doctors').error(new ProgressEvent('error'));
    await settle();

    const alert = page().querySelector('[role="alert"]')!;
    expect(alert.textContent).toContain('تعذّر تحميل قائمة الخدمات');
    expect(alert.querySelector('a[href="tel:+201016033698"]')).not.toBeNull();
    expect(page().querySelector('.service')).toBeNull();
    for (const name of approvedNames) expect(text()).not.toContain(name);

    alert.querySelector<HTMLButtonElement>('button')!.click();
    await settle();
    await answerCatalog({ items: [{ id: 's-1', name: 'Checkup', durationMinutes: 30, doctorIds: ['d-1'] }] });

    expect(names()).toEqual(['Checkup']);
    expect(page().querySelector('[role="alert"]')).toBeNull();
  });

  it('treats a response without a service list as a failure', async () => {
    await setUp();
    await answerCatalog({}, {});

    expect(page().querySelector('[role="alert"]')?.textContent).toContain('تعذّر تحميل قائمة الخدمات');
    expect(page().querySelector('.service')).toBeNull();
  });

  it('still lists the services, without doctor names, when only the doctor list fails', async () => {
    await setUp();
    http().expectOne('/api/services').flush({ items: [{ id: 's-1', name: 'Checkup', durationMinutes: 30, doctorIds: ['d-1'] }] });
    http().expectOne('/api/doctors').error(new ProgressEvent('error'));
    await settle();

    expect(names()).toEqual(['Checkup']);
    expect(page().querySelector('.service')?.textContent).not.toContain('الطبيب');
  });

  it('requests nothing while prerendering, so no catalog or booking state can be written into static HTML', async () => {
    await setUp('server');

    expect(http().match(() => true)).toEqual([]);
    expect(text()).toContain('جارٍ تحميل قائمة الخدمات');
    expect(page().querySelector('.service')).toBeNull();
    expect(page().querySelector('[role="status"]')?.textContent).toContain('بالاتصال بالعيادة');
  });
});
