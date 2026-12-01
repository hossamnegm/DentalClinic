import { HttpErrorResponse, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../../app.routes';
import { provideBrand } from '../../core/brand/provide-brand';
import { TEST_SESSION, appointment, navigateAs, nextRequest, page, settle } from '../../testing/admin-testing';
import { AdminPermission, AdminSession, adminHttpInterceptor } from './auth/admin-auth';
import { clinicError } from './clinic/clinic-admin-api';

/** EDHR-002A: effective permissions drive routes, navigation, requests and controls. Fictional data only. */
function session(roles: string[], permissions: AdminPermission[], extra: Partial<AdminSession> = {}): AdminSession {
  return { ...TEST_SESSION, roles, permissions, linkedDoctorId: null, calendarBlockScope: 'none', ...extra };
}

const OWNER = session(['owner'], ['accounts.manage', 'audit.read', 'booking.configure', 'clinic.configure', 'reports.read']);
const RECEPTIONIST = session(['receptionist'], ['appointments.manage', 'appointments.progress', 'appointments.read']);
const DOCTOR = session(['doctor'], ['appointments.progress', 'appointments.read', 'calendar.blocks.manage'], {
  linkedDoctorId: 'd-1',
  calendarBlockScope: 'own',
});
const DOCTORS = { items: [{ id: 'd-1', name: 'Dr. Alpha' }, { id: 'd-2', name: 'Dr. Beta' }] };

describe('admin permissions', () => {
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
  const navLinks = () => Array.from(element().querySelectorAll('#admin-nav a')).map((a) => a.getAttribute('href'));
  const buttons = () => Array.from(element().querySelectorAll('button')).map((b) => b.textContent?.trim() ?? '');

  async function openCalendar(who: AdminSession): Promise<void> {
    await navigateAs(harness, '/admin/appointments', who);
    (await nextRequest((r) => r.request.url === '/api/doctors', 'doctors')).flush(DOCTORS);
    (await nextRequest((r) => r.request.url === '/api/admin/appointments', 'appointments')).flush(
      page([appointment({ startLocal: '2030-01-05T10:00:00+02:00' })]),
    );
    await settle();
  }

  it('explains a booking conflict without references to an account that gets none', () => {
    const conflict = new HttpErrorResponse({ status: 409, error: { code: 'clinic.change_affects_bookings', affectedAppointments: 2 } });

    const result = clinicError(conflict);

    expect(result.references).toEqual([]);
    expect(result.message).toContain('2');
    expect(result.message).toContain('اطلب ممن لديه صلاحية المواعيد');
  });

  it('gives an owner reports and configuration without ever requesting appointments', async () => {
    await navigateAs(harness, '/admin', OWNER);
    (await nextRequest((r) => r.request.url === '/api/admin/reports/appointments', 'report')).flush({}, { status: 503, statusText: 'x' });
    await settle();

    expect(http.match((r) => r.url.startsWith('/api/admin/appointments') || r.url.startsWith('/api/admin/calendar'))).toEqual([]);
    expect(navLinks()).toContain('/admin/reports');
    expect(navLinks()).not.toContain('/admin/appointments');
  });

  it('shows the no-permission page, requesting nothing, for a route the account lacks', async () => {
    await navigateAs(harness, '/admin/appointments', OWNER);

    expect(TestBed.inject(Router).url).toBe('/admin/forbidden');
    expect(element().textContent).toContain('لا تملك صلاحية');
    expect(http.match((r) => r.url.startsWith('/api/'))).toEqual([]);
  });

  for (const url of ['/admin/reports', '/admin/doctors', '/admin/services', '/admin/booking-settings', '/admin/doctors/d-1/schedule']) {
    it(`refuses ${url} to a receptionist by direct navigation`, async () => {
      await navigateAs(harness, url, RECEPTIONIST);

      expect(TestBed.inject(Router).url).toBe('/admin/forbidden');
      expect(http.match((r) => r.url.startsWith('/api/'))).toEqual([]);
    });
  }

  it('gives a receptionist booking but no block, report or configuration controls', async () => {
    await openCalendar(RECEPTIONIST);

    expect(buttons().some((b) => b.includes('حجز موعد'))).toBe(true);
    expect(buttons().some((b) => b.includes('حجب وقت'))).toBe(false);
    expect(navLinks()).toEqual(['/admin', '/admin/appointments', '/']);
  });

  it('gives a linked doctor block controls for the own doctor only and no booking', async () => {
    await openCalendar(DOCTOR);

    expect(buttons().some((b) => b.includes('حجز موعد'))).toBe(false);
    Array.from(element().querySelectorAll('button'))
      .find((b) => b.textContent?.includes('حجب وقت'))!
      .click();
    await settle();
    const options = Array.from(element().querySelectorAll<HTMLOptionElement>('#block-doctor option')).map((o) => o.value);
    expect(options).toEqual(['', 'd-1']);
  });

  it('gives a doctor without an active link no block controls', async () => {
    await openCalendar({ ...DOCTOR, linkedDoctorId: null, calendarBlockScope: 'none' });

    expect(buttons().some((b) => b.includes('حجب وقت'))).toBe(false);
  });

  it('leaves the page, dropping its data, when a 403 reveals that the permission is gone', async () => {
    await openCalendar(TEST_SESSION);
    expect(element().textContent).toContain('Patient One');
    Array.from(element().querySelectorAll('button'))
      .find((b) => b.textContent?.includes('اليوم التالي') || b.textContent?.includes('الأسبوع التالي'))!
      .click();

    (await nextRequest((r) => r.request.url === '/api/admin/appointments', 'appointments')).flush(
      { code: 'auth.forbidden' },
      { status: 403, statusText: 'Forbidden' },
    );
    (await nextRequest((r) => r.request.url === '/api/admin/auth/me', 'me')).flush(OWNER);
    await settle();

    expect(TestBed.inject(Router).url).toBe('/admin/forbidden');
    expect(element().textContent).not.toContain('Patient One');
    expect(navLinks()).not.toContain('/admin/appointments');
  });

  it('signs out locally when the permission refresh finds the session gone', async () => {
    await openCalendar(TEST_SESSION);
    Array.from(element().querySelectorAll('button'))
      .find((b) => b.textContent?.includes('الأسبوع التالي'))!
      .click();

    (await nextRequest((r) => r.request.url === '/api/admin/appointments', 'appointments')).flush(
      { code: 'auth.forbidden' },
      { status: 403, statusText: 'Forbidden' },
    );
    (await nextRequest((r) => r.request.url === '/api/admin/auth/me', 'me')).flush(
      { code: 'auth.unauthenticated' },
      { status: 401, statusText: 'Unauthorized' },
    );
    for (let i = 0; i < 50 && !TestBed.inject(Router).url.includes('/admin/login'); i++) await settle(); // lazy login page

    expect(TestBed.inject(Router).url).toContain('/admin/login');
    expect(element().textContent).not.toContain('Patient One');
  });
});
