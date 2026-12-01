import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../../../app.routes';
import { provideBrand } from '../../../core/brand/provide-brand';
import { TEST_SESSION, navigateAs, nextRequest, settle } from '../../../testing/admin-testing';
import { AdminPermission, AdminSession, adminHttpInterceptor } from '../auth/admin-auth';
import { ACCESS_AUDIT_URL, AccessAuditItem } from './admin-audit-api';

/** EDHR-002A audit viewer. Fictional data only. */
function session(roles: string[], permissions: AdminPermission[]): AdminSession {
  return { ...TEST_SESSION, roles, permissions, linkedDoctorId: null, calendarBlockScope: 'none' };
}

const OWNER = session(['owner'], ['accounts.manage', 'audit.read', 'booking.configure', 'clinic.configure', 'reports.read']);
const OTHERS: readonly [string, AdminSession][] = [
  ['clinic_admin', TEST_SESSION],
  ['doctor', session(['doctor'], ['appointments.progress', 'appointments.read', 'calendar.blocks.manage'])],
  ['receptionist', session(['receptionist'], ['appointments.manage', 'appointments.progress', 'appointments.read'])],
];
const STAFF = '11111111-2222-3333-4444-555555555555';

function entry(id: string, overrides: Partial<AccessAuditItem> = {}): AccessAuditItem {
  return {
    id,
    occurredAtUtc: '2030-01-05T09:10:11.123Z',
    actorKind: 'staff',
    staffAccountId: STAFF,
    sessionId: null,
    permission: 'appointments.read',
    action: 'read',
    resourceType: 'appointment',
    resourceId: null,
    outcome: 'allowed',
    route: 'GET /api/admin/appointments/{reference}',
    detail: null,
    ...overrides,
  };
}

describe('admin audit page', () => {
  let harness: RouterTestingHarness;
  let http: HttpTestingController;

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [
        provideBrand(),
        provideRouter(routes, withComponentInputBinding()),
        provideHttpClient(withInterceptors([adminHttpInterceptor])),
        provideHttpClientTesting(),
      ],
    });
    harness = await RouterTestingHarness.create();
    http = TestBed.inject(HttpTestingController);
  });

  const element = () => harness.routeNativeElement!;
  const text = () => element().textContent ?? '';
  const entries = () => element().querySelectorAll('li.entry');
  const click = (label: string) =>
    Array.from(element().querySelectorAll('button'))
      .find((b) => b.textContent?.trim() === label)!
      .click();
  const auditRequest = () => nextRequest((r) => r.request.url === ACCESS_AUDIT_URL, 'audit');

  async function openAs(items: AccessAuditItem[], nextCursor: string | null = null): Promise<void> {
    await navigateAs(harness, '/admin/audit', OWNER);
    (await auditRequest()).flush({ items, nextCursor });
    await settle();
  }

  function choose(selector: string, value: string): void {
    const control = element().querySelector<HTMLSelectElement | HTMLInputElement>(selector)!;
    control.value = value;
    control.dispatchEvent(new Event(control instanceof HTMLSelectElement ? 'change' : 'input'));
  }

  it('offers the page to the owner and shows codes without an appointment id the server withheld', async () => {
    await openAs([entry('a'), entry('b', { outcome: 'denied', action: 'request', resourceType: null })]);

    expect(Array.from(element().querySelectorAll('#admin-nav a')).map((a) => a.getAttribute('href'))).toContain('/admin/audit');
    expect(entries().length).toBe(2);
    expect(entries()[0].textContent).toContain('عرض تفاصيل');
    expect(entries()[0].textContent).toContain('موعد');
    expect(entries()[0].textContent).toContain('2030-01-05 09:10:11');
    expect(entries()[1].textContent).toContain('مرفوض');
    expect(http.match((r) => r.url.startsWith('/api/admin/appointments'))).toEqual([]);
  });

  it('names patient resources and reads a release by what was released', async () => {
    await openAs([
      entry('a', { action: 'release', resourceType: 'patient_channel' }),
      entry('b', { action: 'release', resourceType: 'calendar_block' }),
      entry('c', { resourceType: 'patient' }),
      entry('d', { resourceType: 'patient_review' }),
    ]);

    expect(entries()[0].textContent).toContain('إلغاء صلاحية رقم');
    expect(entries()[0].textContent).not.toContain('وقت محجوب');
    expect(entries()[1].textContent).toContain('تحرير وقت محجوب');
    expect(entries()[2].textContent).toContain('سجل مريض');
    expect(entries()[3].textContent).toContain('حالة مراجعة');
  });

  it('pages with the cursor and sends only the chosen filters, from the first page', async () => {
    await openAs([entry('a')], 'next-1');

    click('تحميل المزيد');
    const more = await auditRequest();
    expect(more.request.params.get('cursor')).toBe('next-1');
    more.flush({ items: [entry('b')], nextCursor: null });
    await settle();
    expect(entries().length).toBe(2);
    expect(text()).not.toContain('تحميل المزيد');

    choose('#audit-outcome', 'denied');
    choose('#audit-action', 'read');
    choose('#audit-staff', STAFF);
    click('تطبيق');
    const filtered = await auditRequest();
    expect(filtered.request.params.keys().sort()).toEqual(['action', 'outcome', 'staffAccountId']);
    expect(filtered.request.params.get('outcome')).toBe('denied');
    filtered.flush({ items: [], nextCursor: null });
    await settle();
    expect(text()).toContain('لا توجد سطور مطابقة');
  });

  it('refuses a malformed staff id without a request', async () => {
    await openAs([entry('a')]);

    choose('#audit-staff', 'not-an-id');
    click('تطبيق');
    await settle();

    expect(text()).toContain('معرّف الموظف غير صحيح');
    expect(http.match((r) => r.url === ACCESS_AUDIT_URL)).toEqual([]);
  });

  it('explains a failed load and retries it', async () => {
    await navigateAs(harness, '/admin/audit', OWNER);
    (await auditRequest()).flush({ code: 'audit.unavailable' }, { status: 503, statusText: 'x' });
    await settle();
    expect(text()).toContain('لم تُعرض البيانات');
    expect(entries().length).toBe(0);

    click('إعادة المحاولة');
    (await auditRequest()).flush({ items: [entry('a')], nextCursor: null });
    await settle();
    expect(entries().length).toBe(1);
  });

  for (const [role, who] of OTHERS) {
    it(`refuses direct navigation by ${role} without requesting anything, and shows no link`, async () => {
      await navigateAs(harness, '/admin/audit', who);

      expect(TestBed.inject(Router).url).toBe('/admin/forbidden');
      expect(element().querySelector('#admin-nav a[href="/admin/audit"]')).toBeNull();
      expect(http.match((r) => r.url.startsWith('/api/'))).toEqual([]);
    });
  }

  it('leaves the page when the permission is gone', async () => {
    await openAs([entry('a')], 'next-1');

    click('تحميل المزيد');
    (await auditRequest()).flush({ code: 'auth.forbidden' }, { status: 403, statusText: 'Forbidden' });
    (await nextRequest((r) => r.request.url === '/api/admin/auth/me', 'me')).flush(TEST_SESSION);
    await settle();

    expect(TestBed.inject(Router).url).toBe('/admin/forbidden');
    expect(entries().length).toBe(0);
  });

  it('signs out locally when the session is gone', async () => {
    await openAs([entry('a')], 'next-1');

    click('تحميل المزيد');
    (await auditRequest()).flush({ code: 'auth.unauthenticated' }, { status: 401, statusText: 'Unauthorized' });
    for (let i = 0; i < 50 && !TestBed.inject(Router).url.includes('/admin/login'); i++) await settle(); // lazy login page

    expect(TestBed.inject(Router).url).toContain('/admin/login');
    expect(entries().length).toBe(0);
  });
});
