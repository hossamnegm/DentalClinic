import { provideHttpClient, withFetch, withInterceptors } from '@angular/common/http';
import { HttpTestingController } from '@angular/common/http/testing';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../../../app.routes';
import { provideBrand } from '../../../core/brand/provide-brand';
import { TEST_SESSION, navigateAs, nextRequest, settle, unauthorized } from '../../../testing/admin-testing';
import { FABRICATED_FACT_PATTERN, headingOutlineProblem } from '../../../testing/page-checks';
import { adminHttpInterceptor } from '../auth/admin-auth';
import { By } from '@angular/platform-browser';
import { AdminBookingSettingsPage } from './admin-booking-settings-page';
import { BookingSettings } from './booking-settings-api';

/** /admin/booking-settings against mocked HTTP: values, version and outcomes always come from the server. */
describe('admin booking settings page', () => {
  let harness: RouterTestingHarness;
  const http = () => TestBed.inject(HttpTestingController);
  const root = () => harness.fixture.nativeElement as HTMLElement;
  const text = () => root().textContent ?? '';
  const query = <T extends Element = HTMLElement>(selector: string) => root().querySelector<T>(selector);
  const input = (id: string) => query<HTMLInputElement>(`#${id}`)!;
  const button = (label: string) => [...root().querySelectorAll<HTMLButtonElement>('button')].find((b) => b.textContent?.trim() === label)!;
  const get = () => nextRequest((r) => r.request.method === 'GET' && r.request.url === '/api/admin/booking-settings', 'GET settings');
  const put = () => nextRequest((r) => r.request.method === 'PUT' && r.request.url === '/api/admin/booking-settings', 'PUT settings');
  const pendingPuts = () => http().match((r) => r.method === 'PUT' && r.url === '/api/admin/booking-settings');

  const LIMITS = {
    slotIncrementMinutes: { min: 5, max: 240 },
    minimumLeadTimeMinutes: { min: 0, max: 10080 },
    maximumDaysAhead: { min: 0, max: 90 },
  };
  const BASELINE: BookingSettings = {
    timeZoneId: 'Africa/Cairo',
    slotIncrementMinutes: 15,
    minimumLeadTimeMinutes: 60,
    maximumDaysAhead: 30,
    version: 1,
    updatedAtUtc: '2030-01-01T08:00:00Z',
    updatedByStaffId: null,
    limits: LIMITS,
  };
  const EDITED: BookingSettings = { ...BASELINE, slotIncrementMinutes: 20, minimumLeadTimeMinutes: 90, maximumDaysAhead: 45, version: 2, updatedByStaffId: 'staff-1' };

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [
        provideRouter(routes, withComponentInputBinding()),
        provideBrand(),
        provideHttpClient(withFetch(), withInterceptors([adminHttpInterceptor])),
        provideHttpClientTesting(),
      ],
    });
    harness = await RouterTestingHarness.create();
  });

  afterEach(() => {
    localStorage.clear();
    sessionStorage.clear();
  });

  async function open(settings: BookingSettings = BASELINE): Promise<void> {
    await navigateAs(harness, '/admin/booking-settings', TEST_SESSION);
    (await get()).flush(settings);
    await settle();
  }

  async function type(id: string, value: string): Promise<void> {
    const field = input(id);
    field.value = value;
    field.dispatchEvent(new Event('input'));
    await settle();
  }

  async function submit(): Promise<void> {
    query<HTMLFormElement>('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    await settle();
  }

  it('is behind the admin guard', async () => {
    await navigateAs(harness, '/admin/booking-settings', null);
    expect(TestBed.inject(Router).url).toContain('/admin/login');
    expect(http().match((r) => r.url === '/api/admin/booking-settings')).toEqual([]);
  });

  it('is reached from a real, active sidebar link', async () => {
    await open();
    const link = query<HTMLAnchorElement>('nav#admin-nav a[href="/admin/booking-settings"]')!;
    expect(link.textContent?.trim()).toBe('إعدادات الحجز');
    expect(link.getAttribute('aria-current')).toBe('page');
    expect(document.title).toContain('إعدادات الحجز');
  });

  it('shows the persisted values, version, read-only clinic zone and baseline origin from the API, with labelled fields', async () => {
    await open();

    expect(input('setting-slot').value).toBe('15');
    expect(input('setting-lead').value).toBe('60');
    expect(input('setting-days').value).toBe('30');
    expect(text()).toContain('شبكة 15 دقيقة');
    expect(text()).toContain('مهلة 60 دقيقة');
    expect(text()).toContain('حجز حتى 30 يومًا مقدمًا');
    expect(text()).toContain('Africa/Cairo');
    expect(text()).toContain('للعرض فقط');
    expect(text()).toContain('القيم الأولية المعتمدة');
    expect(root().querySelectorAll('input').length).toBe(3); // no time zone editor
    for (const id of ['setting-slot', 'setting-lead', 'setting-days']) {
      const field = input(id);
      expect(query(`label[for="${id}"]`)?.textContent?.trim()).toBeTruthy();
      for (const described of field.getAttribute('aria-describedby')!.split(' ')) expect(query(`#${described}`)).not.toBeNull();
      expect(field.getAttribute('aria-required')).toBe('true');
    }
    expect(input('setting-slot').getAttribute('min')).toBe('5');
    expect(input('setting-lead').getAttribute('max')).toBe('10080');
    expect(input('setting-days').getAttribute('max')).toBe('90');
    expect(headingOutlineProblem(root())).toBeNull();
    expect(text()).not.toMatch(FABRICATED_FACT_PATTERN);
  });

  it('loads other persisted values (nothing hardcoded) and names the staff origin of the last edit', async () => {
    await open(EDITED);

    expect(input('setting-slot').value).toBe('20');
    expect(input('setting-lead').value).toBe('90');
    expect(input('setting-days').value).toBe('45');
    expect(text()).toContain('بواسطة أحد موظفي الإدارة');
    expect(text()).toContain('الإصدار 2');
  });

  it('saves exactly the three values plus the loaded version with the CSRF token, once, then shows the re-read server values', async () => {
    await open();
    await type('setting-slot', '20');
    await type('setting-lead', '90');
    await type('setting-days', '45');
    expect(text()).toContain('تغييرات غير محفوظة');

    await submit();
    await submit(); // a second submit while saving does nothing
    const request = await put();
    expect(pendingPuts()).toEqual([]);
    expect(request.request.body).toEqual({ slotIncrementMinutes: 20, minimumLeadTimeMinutes: 90, maximumDaysAhead: 45, expectedVersion: 1 });
    expect(request.request.headers.get('X-CSRF-TOKEN')).toBe('test-csrf-token');
    expect(button('جارٍ الحفظ…').disabled).toBe(true);
    request.flush({ changed: true, settings: EDITED });
    await settle();

    (await get()).flush(EDITED); // refreshed from the server after the save
    await settle();
    expect(text()).toContain('تم حفظ إعدادات الحجز (الإصدار 2)');
    expect(text()).toContain('شبكة 20 دقيقة');
    expect(text()).not.toContain('تغييرات غير محفوظة');
    expect(JSON.stringify({ ...localStorage }) + JSON.stringify({ ...sessionStorage })).toBe('{}{}');
  });

  it('reports an identical save as "no change"', async () => {
    await open();
    await submit();
    (await put()).flush({ changed: false, settings: BASELINE });
    await settle();
    (await get()).flush(BASELINE);
    await settle();
    expect(text()).toContain('لا تغيير');
  });

  it('validates whole numbers inside the server bounds before calling the server, and Cancel restores the loaded values', async () => {
    await open();
    for (const [id, value] of [['setting-slot', '4'], ['setting-lead', '10081'], ['setting-days', '7.5']] as const) {
      await type(id, value);
    }
    await submit();

    expect(pendingPuts()).toEqual([]);
    expect(input('setting-slot').getAttribute('aria-invalid')).toBe('true');
    expect(input('setting-lead').getAttribute('aria-invalid')).toBe('true');
    expect(input('setting-days').getAttribute('aria-invalid')).toBe('true');
    expect(query('#setting-slot-error')?.textContent).toContain('من 5 إلى 240');
    expect(query('#setting-days-error')?.textContent).toContain('عددًا صحيحًا');

    button('تراجع عن التغييرات').click();
    await settle();
    expect([input('setting-slot').value, input('setting-lead').value, input('setting-days').value]).toEqual(['15', '60', '30']);
    expect(input('setting-slot').getAttribute('aria-invalid')).toBeNull();
    expect(button('تراجع عن التغييرات').disabled).toBe(true);
  });

  it('on 412 keeps the other admin\'s change, blocks saving and only continues after an explicit reload', async () => {
    await open();
    await type('setting-slot', '30');
    await submit();
    (await put()).flush({ code: 'admin.booking_settings_version_mismatch' }, { status: 412, statusText: 'Precondition Failed' });
    await settle();

    expect(query('#settings-problem')?.textContent).toContain('حفظ موظف آخر');
    expect(button('حفظ الإعدادات').disabled).toBe(true);
    await submit();
    expect(pendingPuts()).toEqual([]); // never resubmitted blindly

    button('إعادة تحميل الإعدادات').click();
    (await get()).flush(EDITED);
    await settle();
    expect(input('setting-slot').value).toBe('20'); // the other admin's value, shown before any new attempt
    expect(button('حفظ الإعدادات').disabled).toBe(false);
    await type('setting-slot', '30');
    await submit();
    expect((await put()).request.body.expectedVersion).toBe(2);
  });

  it('after a lost response or a 5xx requires a reload before any retry', async () => {
    await open();
    await type('setting-slot', '30');
    await submit();
    (await put()).error(new ProgressEvent('error'), { status: 0, statusText: '' });
    await settle();
    expect(query('#settings-problem')?.textContent).toContain('لا نعرف إن حُفظت');
    expect(button('حفظ الإعدادات').disabled).toBe(true);

    button('إعادة تحميل الإعدادات').click();
    (await get()).flush(BASELINE);
    await settle();
    await type('setting-slot', '30');
    await submit();
    (await put()).flush({ code: 'admin.booking_settings_unavailable' }, { status: 503, statusText: 'Service Unavailable' });
    await settle();
    expect(query('#settings-problem')?.textContent).toContain('تعذّر حفظ إعدادات الحجز');
    expect(button('حفظ الإعدادات').disabled).toBe(true);
  });

  it('marks fields the server rejected (400) and lets the admin correct them', async () => {
    await open();
    await submit();
    (await put()).flush(
      { code: 'admin.invalid_booking_settings', errors: { maximumDaysAhead: ['out of range'] } },
      { status: 400, statusText: 'Bad Request' },
    );
    await settle();

    expect(input('setting-days').getAttribute('aria-invalid')).toBe('true');
    expect(button('حفظ الإعدادات').disabled).toBe(false);
    await type('setting-days', '20');
    expect(query('#settings-problem')).toBeNull();
  });

  it('explains forbidden and unavailable loads and retries on request', async () => {
    await navigateAs(harness, '/admin/booking-settings', TEST_SESSION);
    (await get()).flush({ code: 'auth.forbidden' }, { status: 403, statusText: 'Forbidden' });
    await settle();
    expect(text()).toContain('ليس لهذا الحساب صلاحية');
    expect(root().querySelectorAll('input').length).toBe(0);

    button('إعادة المحاولة').click();
    (await get()).flush({ code: 'admin.booking_settings_unavailable' }, { status: 503, statusText: 'Service Unavailable' });
    await settle();
    expect(text()).toContain('غير متاحة الآن');

    button('إعادة المحاولة').click();
    (await get()).flush(BASELINE);
    await settle();
    expect(input('setting-slot').value).toBe('15');
  });

  it('a 401 ends the session and returns to the login page', async () => {
    await navigateAs(harness, '/admin/booking-settings', TEST_SESSION);
    (await get()).flush({ code: 'auth.unauthenticated' }, unauthorized);
    await settle();
    await settle();
    expect(TestBed.inject(Router).url).toContain('/admin/login');
  });

  it('ignores an older response that arrives after a newer one', async () => {
    await open();
    const page = harness.fixture.debugElement.query(By.directive(AdminBookingSettingsPage)).componentInstance as unknown as { load(): Promise<void> };
    void page.load();
    void page.load();
    const [older, newer] = http().match((r) => r.method === 'GET' && r.url === '/api/admin/booking-settings');
    newer.flush(EDITED);
    older.flush(BASELINE);
    await settle();

    expect(input('setting-slot').value).toBe('20');
    expect(text()).toContain('الإصدار 2');
  });
});
