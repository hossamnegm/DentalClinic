import { HttpClient, provideHttpClient, withFetch, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { firstValueFrom } from 'rxjs';
import { routes } from '../../app.routes';
import { provideBrand } from '../../core/brand/provide-brand';
import { FABRICATED_FACT_PATTERN, headingOutlineProblem } from '../../testing/page-checks';
import { TEST_SESSION, appointment, navigateAs, nextRequest, page, settle, unauthorized } from '../../testing/admin-testing';
import { adminHttpInterceptor, safeAdminReturnUrl } from './auth/admin-auth';

/**
 * Admin portal against mocked HTTP with the real router, guard, interceptor and pages. The server is the authority;
 * these tests pin what the UI does with its answers and that nothing private reaches browser storage.
 */
describe('admin portal', () => {
  let harness: RouterTestingHarness;
  const http = () => TestBed.inject(HttpTestingController);
  const root = () => harness.fixture.nativeElement as HTMLElement;
  const text = () => root().textContent ?? '';
  const url = () => TestBed.inject(Router).url;
  const query = <T extends Element = HTMLElement>(selector: string) => root().querySelector<T>(selector);

  beforeEach(async () => {
    localStorage.clear();
    sessionStorage.clear();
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
    expect(localStorage.length).toBe(0);
    expect(sessionStorage.length).toBe(0);
    expect(document.cookie).toBe(''); // the session cookie is HttpOnly: never visible to, or written by, the app
  });

  async function signInThroughForm(username = 'owner.test', password = 'fictional-test-passphrase') {
    query<HTMLInputElement>('#admin-username')!.value = username;
    query<HTMLInputElement>('#admin-password')!.value = password;
    query<HTMLFormElement>('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    (await nextRequest((r) => r.request.url === '/api/admin/auth/csrf', 'csrf')).flush({ token: 'anon-token' });
    return nextRequest((r) => r.request.url === '/api/admin/auth/login', 'login');
  }

  const SUMMARY = { from: '2030-01-05', to: '2030-01-05', timeZone: 'Africa/Cairo', total: 9, confirmed: 2, checkedIn: 1, inProgress: 1, completed: 3, cancelled: 1, noShow: 1 };

  async function answerDashboard(items = [appointment({ startLocal: '2030-01-05T10:00:00+02:00' })], summary: object = SUMMARY) {
    const request = await nextRequest((r) => r.request.url === '/api/admin/appointments', 'dashboard appointments');
    expect(request.request.params.get('limit')).toBe('100');
    request.flush(page(items));
    const report = await nextRequest((r) => r.request.url === '/api/admin/reports/appointments', 'dashboard summary');
    expect(report.request.params.keys()).toEqual([]); // the server's clinic-local today
    report.flush(summary);
    await settle();
  }

  describe('guard', () => {
    for (const target of ['/admin', '/admin/appointments', '/admin/no-such-page']) {
      it(`sends anonymous visitors of ${target} to the login page without loading admin data`, async () => {
        await navigateAs(harness, target, null);

        expect(url()).toBe(`/admin/login?returnUrl=${encodeURIComponent(target)}`);
        expect(query('dc-admin-login-page h1')?.textContent).toContain('تسجيل دخول الإدارة');
        expect(query('dc-admin-layout')).toBeNull();
        expect(http().match((r) => r.url.startsWith('/api/admin/appointments'))).toEqual([]);
      });
    }

    it('only accepts /admin paths as return URLs (no open redirect)', () => {
      expect(safeAdminReturnUrl('/admin/appointments')).toBe('/admin/appointments');
      expect(safeAdminReturnUrl('https://evil.example/admin')).toBe('/admin');
      expect(safeAdminReturnUrl('//evil.example')).toBe('/admin');
      expect(safeAdminReturnUrl('/admin/login')).toBe('/admin');
      expect(safeAdminReturnUrl('/admin\\evil')).toBe('/admin');
      expect(safeAdminReturnUrl(undefined)).toBe('/admin');
    });
  });

  describe('login page', () => {
    beforeEach(async () => {
      await navigateAs(harness, '/admin/login?returnUrl=%2Fadmin%2Fappointments', null);
    });

    it('is an Arabic RTL page with labelled fields and no registration or recovery', () => {
      expect(query('#admin-username')?.getAttribute('autocomplete')).toBe('username');
      expect(query('#admin-username')?.getAttribute('dir')).toBe('ltr');
      expect(query('#admin-password')?.getAttribute('type')).toBe('password');
      expect(query('#admin-password')?.getAttribute('autocomplete')).toBe('current-password');
      expect(query('label[for="admin-username"]')?.textContent).toContain('اسم المستخدم');
      expect(query('label[for="admin-password"]')?.textContent).toContain('كلمة المرور');
      expect(text()).not.toMatch(/إنشاء حساب جديد|نسيت كلمة المرور/);
      expect(headingOutlineProblem(root())).toBeNull();
      expect(text()).not.toMatch(FABRICATED_FACT_PATTERN);
    });

    it('signs in with the CSRF token, refreshes it for the new identity and goes to the return URL', async () => {
      const login = await signInThroughForm();

      expect(login.request.method).toBe('POST');
      expect(login.request.headers.get('X-CSRF-TOKEN')).toBe('anon-token');
      expect(login.request.body).toEqual({ username: 'owner.test', password: 'fictional-test-passphrase' });
      login.flush(TEST_SESSION);
      (await nextRequest((r) => r.request.url === '/api/admin/auth/csrf', 'post-login csrf')).flush({ token: 'user-token' });
      const list = await nextRequest((r) => r.request.url === '/api/admin/appointments', 'appointments');
      list.flush(page([]));
      await settle();

      expect(url()).toBe('/admin/appointments');
      expect(query('.topbar')?.textContent).toContain('Test Owner');
      expect(query<HTMLInputElement>('#admin-password')).toBeNull();
    });

    it('shows one generic message for any failed sign-in and clears the password', async () => {
      const login = await signInThroughForm('owner.test', 'wrong-but-long-password');
      login.flush({ code: 'auth.invalid_credentials' }, unauthorized);
      await settle();

      const alert = query('[role="alert"]');
      expect(alert?.textContent).toContain('اسم المستخدم أو كلمة المرور غير صحيحة');
      expect(query<HTMLInputElement>('#admin-password')!.value).toBe('');
      expect(query('#admin-password')?.getAttribute('aria-invalid')).toBe('true');
      expect(url()).toContain('/admin/login');
    });

    it('explains rate limiting', async () => {
      const login = await signInThroughForm();
      login.flush({ code: 'rate_limit.exceeded' }, { status: 429, statusText: 'Too Many Requests' });
      await settle();

      expect(query('[role="alert"]')?.textContent).toContain('محاولات كثيرة');
    });

    it('asks for both fields before calling the server', async () => {
      query<HTMLFormElement>('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
      await settle();

      expect(query('[role="alert"]')?.textContent).toContain('أدخل اسم المستخدم وكلمة المرور');
      expect(http().match(() => true)).toEqual([]);
    });
  });

  describe('signed in', () => {
    it('shows today on the dashboard from the real API with the clinic time zone', async () => {
      await navigateAs(harness, '/admin', TEST_SESSION);
      await answerDashboard([
        appointment({ id: 'a', startLocal: '2030-01-05T10:00:00+02:00', reference: 'DC-AAAAA-AAAAA' }),
        appointment({ id: 'b', startLocal: '2030-01-07T11:00:00+02:00', reference: 'DC-BBBBB-BBBBB' }),
      ]);

      expect(query('dc-admin-dashboard-page h1')?.textContent).toContain('لوحة الإدارة');
      expect(text()).toContain('مرحبًا Test Owner');
      const stats = [...root().querySelectorAll('.stat__value')].map((s) => s.textContent?.trim());
      expect(stats.slice(0, 2)).toEqual(['1', '2']);
      expect(text()).toContain('Africa/Cairo');
      expect(root().querySelectorAll('.today dc-appointment-item').length).toBe(1);
      expect(text()).toContain('10:00');
      const phone = query('.today a[href^="tel:"] bdi[dir="ltr"]');
      expect(phone?.textContent).toBe('+15550100001');
      expect(headingOutlineProblem(root())).toBeNull();
      expect(text()).not.toMatch(FABRICATED_FACT_PATTERN);
    });

    it('today\'s summary is the exact report aggregate (not the 100-item page) and links to the reports page', async () => {
      await navigateAs(harness, '/admin', TEST_SESSION);
      await answerDashboard();

      expect([...root().querySelectorAll('.summary__value')].map((v) => v.textContent?.trim())).toEqual(['9', '3', '1', '1']);
      expect(query('.summary a')?.getAttribute('href')).toBe('/admin/reports');
      expect(text()).toContain('عدد دقيق لمواعيد اليوم');
    });

    it('completed, cancelled and no-show appointments are never counted as upcoming or shown as the next appointment', async () => {
      await navigateAs(harness, '/admin', TEST_SESSION);
      await answerDashboard([
        appointment({ id: 'a', startLocal: '2099-01-05T09:00:00+02:00', startAtUtc: '2099-01-05T07:00:00Z', calendarDate: '2099-01-05', status: 'completed' }),
        appointment({ id: 'b', startLocal: '2099-01-05T09:30:00+02:00', startAtUtc: '2099-01-05T07:30:00Z', calendarDate: '2099-01-05', status: 'no_show' }),
        appointment({ id: 'c', startLocal: '2099-01-05T10:00:00+02:00', startAtUtc: '2099-01-05T08:00:00Z', calendarDate: '2099-01-05', status: 'cancelled' }),
        appointment({ id: 'd', startLocal: '2099-01-05T11:00:00+02:00', startAtUtc: '2099-01-05T09:00:00Z', calendarDate: '2099-01-05', status: 'confirmed' }),
      ]);

      const stats = [...root().querySelectorAll('.stat__value')].map((s) => s.textContent?.trim());
      expect(stats[1]).toBe('1'); // only the confirmed one is upcoming work
      expect(stats[2]).toContain('11:00');
    });

    it('a failing summary keeps the operational list and offers its own retry', async () => {
      await navigateAs(harness, '/admin', TEST_SESSION);
      (await nextRequest((r) => r.request.url === '/api/admin/appointments', 'dashboard appointments')).flush(page([appointment({ startLocal: '2030-01-05T10:00:00+02:00' })]));
      (await nextRequest((r) => r.request.url === '/api/admin/reports/appointments', 'summary')).error(new ProgressEvent('error'), { status: 0, statusText: 'Unknown Error' });
      await settle();

      expect(root().querySelectorAll('.today dc-appointment-item').length).toBe(1);
      expect(query('.summary [role="alert"]')?.textContent).toContain('تعذّر الاتصال');
      [...root().querySelectorAll<HTMLButtonElement>('.summary button')].find((b) => b.textContent?.includes('إعادة المحاولة'))!.click();
      (await nextRequest((r) => r.request.url === '/api/admin/reports/appointments', 'summary retry')).flush(SUMMARY);
      await settle();
      expect([...root().querySelectorAll('.summary__value')].map((v) => v.textContent?.trim())).toEqual(['9', '3', '1', '1']);
    });

    it('navigation has the dashboard, appointments, clinic pages, booking settings and the public site; future sections stay disabled', async () => {
      await navigateAs(harness, '/admin', TEST_SESSION);
      await answerDashboard();

      const nav = query('nav#admin-nav')!;
      expect([...nav.querySelectorAll('a')].map((a) => a.getAttribute('href'))).toEqual(['/admin', '/admin/appointments', '/admin/reports', '/admin/doctors', '/admin/services', '/admin/booking-settings', '/']);
      const disabled = [...nav.querySelectorAll('[aria-disabled="true"]')];
      expect(disabled.length).toBe(1);
      expect(disabled.every((item) => item.tagName !== 'A')).toBe(true);
      expect(text()).not.toContain('واجهة معاينة فقط');
    });

    it('a 401 from any admin data call ends the session locally and shows the expiry notice', async () => {
      await navigateAs(harness, '/admin/appointments', TEST_SESSION);
      (await nextRequest((r) => r.request.url === '/api/admin/appointments', 'list')).flush({ code: 'auth.unauthenticated' }, unauthorized);
      await settle();
      await settle();

      expect(url()).toBe('/admin/login?returnUrl=%2Fadmin%2Fappointments');
      expect(query('[role="status"]')?.textContent).toContain('انتهت جلستك');
      expect(text()).not.toContain('Patient One');
    });

    it('logout revokes the server session with the CSRF token, clears private data and the guard denies /admin', async () => {
      await navigateAs(harness, '/admin', TEST_SESSION);
      await answerDashboard();
      expect(text()).toContain('Patient One');

      query<HTMLButtonElement>('.topbar__logout')!.click();
      (await nextRequest((r) => r.request.url === '/api/admin/auth/csrf', 'csrf before logout')).flush({ token: 'user-token' });
      const logout = await nextRequest((r) => r.request.url === '/api/admin/auth/logout', 'logout');
      expect(logout.request.method).toBe('POST');
      expect(logout.request.headers.get('X-CSRF-TOKEN')).toBe('user-token');
      logout.flush(null, { status: 204, statusText: 'No Content' });
      await settle();
      await settle();

      expect(url()).toBe('/admin/login');
      expect(text()).not.toContain('Patient One');
      expect(text()).not.toContain('Test Owner');

      // Back to /admin: denied locally without asking the server again (and the server would answer 401 anyway).
      await harness.navigateByUrl('/admin');
      await settle();
      expect(url()).toBe('/admin/login?returnUrl=%2Fadmin');
      expect(http().match((r) => r.url === '/api/admin/appointments')).toEqual([]);
    });

    it('logout still clears everything locally when the server cannot be reached', async () => {
      await navigateAs(harness, '/admin', TEST_SESSION);
      await answerDashboard();

      query<HTMLButtonElement>('.topbar__logout')!.click();
      (await nextRequest((r) => r.request.url === '/api/admin/auth/csrf', 'csrf')).error(new ProgressEvent('error'));
      await settle();
      await settle();

      expect(url()).toBe('/admin/login');
      expect(text()).not.toContain('Patient One');
    });
  });

  describe('interceptor', () => {
    it('after a page reload (session restored, no token in memory) a write first fetches the CSRF token, then sends it', async () => {
      await navigateAs(harness, '/admin/login', TEST_SESSION); // signed in from the cookie, never logged in here
      const client = TestBed.inject(HttpClient);

      void firstValueFrom(client.post('/api/admin/doctors', { name: 'x' })).catch(() => undefined);
      const csrf = await nextRequest((r) => r.request.url === '/api/admin/auth/csrf', 'csrf');
      expect(http().match((r) => r.url === '/api/admin/doctors')).toEqual([]); // the write waits for the token
      csrf.flush({ token: 'restored-token' });
      const post = await nextRequest((r) => r.request.url === '/api/admin/doctors', 'write');

      expect(post.request.headers.get('X-CSRF-TOKEN')).toBe('restored-token');
      post.flush({});
    });

    it('adds the CSRF header only to state-changing admin requests', async () => {
      await navigateAs(harness, '/admin/login', null);
      const client = TestBed.inject(HttpClient);

      void firstValueFrom(client.post('/api/otp/send', {})).catch(() => undefined);
      void firstValueFrom(client.get('/api/admin/appointments')).catch(() => undefined);
      const publicPost = http().expectOne('/api/otp/send');
      const adminGet = http().expectOne('/api/admin/appointments');

      expect(publicPost.request.headers.has('X-CSRF-TOKEN')).toBe(false);
      expect(adminGet.request.headers.has('X-CSRF-TOKEN')).toBe(false);
      expect(publicPost.request.withCredentials).toBe(false);
      publicPost.flush({});
      adminGet.flush(page([]));
    });
  });
});
