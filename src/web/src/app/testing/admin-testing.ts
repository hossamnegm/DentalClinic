import { HttpTestingController, TestRequest } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { RouterTestingHarness } from '@angular/router/testing';
import { AdminAppointment, AdminAppointmentPage } from '../features/admin/appointments/admin-appointments-api';
import { AdminSession } from '../features/admin/auth/admin-auth';

/** Fictional test data only: a clinic_admin account (the compatibility role). */
export const TEST_SESSION: AdminSession = {
  username: 'owner.test',
  displayName: 'Test Owner',
  roles: ['clinic_admin'],
  sessionExpiresAtUtc: '2030-01-05T18:00:00Z',
  permissions: [
    'appointments.read',
    'appointments.manage',
    'appointments.progress',
    'calendar.blocks.manage',
    'clinic.configure',
    'booking.configure',
    'reports.read',
  ],
  linkedDoctorId: null,
  calendarBlockScope: 'all',
};

export async function settle(): Promise<void> {
  TestBed.tick();
  await new Promise((resolve) => setTimeout(resolve));
  TestBed.tick();
}

/** Waits (lazy routes, guards) until a matching request is pending, then returns it. */
export async function nextRequest(match: (r: TestRequest) => boolean, description: string): Promise<TestRequest> {
  const http = TestBed.inject(HttpTestingController);
  for (let i = 0; i < 50; i++) {
    // A write without an in-memory CSRF token first fetches one (session restored from the cookie). Answer those
    // fetches automatically unless this caller is waiting for exactly that request.
    for (const csrf of http.match((request) => request.url === '/api/admin/auth/csrf' && !match({ request } as TestRequest))) {
      csrf.flush({ token: 'test-csrf-token' });
    }
    // The appointments calendar loads manual blocks alongside appointments (MVP-008): answer "no blocks" unless this
    // caller is waiting for that request.
    for (const blocks of http.match((request) => request.url === '/api/admin/calendar/blocks' && request.method === 'GET' && !match({ request } as TestRequest))) {
      blocks.flush({ from: '2030-01-05', to: '2030-01-11', timeZone: 'Africa/Cairo', items: [], truncated: false });
    }
    // match() removes what it returns from the queue, so only take the requests this caller is waiting for.
    const found = http.match((request) => match({ request } as TestRequest));
    for (const extra of found.slice(1)) extra.flush({});
    if (found[0]) return found[0];
    await settle();
  }
  throw new Error(`No pending request: ${description}`);
}

export const unauthorized = { status: 401, statusText: 'Unauthorized' };

export function respondMe(request: TestRequest, session: AdminSession | null): void {
  if (session) request.flush(session);
  else request.flush({ code: 'auth.unauthenticated' }, unauthorized);
}

/** Navigates and answers the guard's GET /api/admin/auth/me (signed in or not). */
export async function navigateAs(harness: RouterTestingHarness, url: string, session: AdminSession | null): Promise<void> {
  const navigation = harness.navigateByUrl(url);
  const me = await nextRequest((r) => r.request.url === '/api/admin/auth/me', 'GET /api/admin/auth/me');
  respondMe(me, session);
  await navigation;
  await settle();
}

export function appointment(overrides: Partial<AdminAppointment> & { startLocal: string }): AdminAppointment {
  const start = overrides.startLocal;
  const hour = Number(start.slice(11, 13));
  const endLocal = `${start.slice(0, 11)}${String(hour).padStart(2, '0')}:30:00+02:00`;
  return {
    id: overrides.id ?? `id-${start}`,
    reference: overrides.reference ?? 'DC-AAAAA-BBBBB',
    status: 'confirmed',
    startAtUtc: overrides.startAtUtc ?? `${start.slice(0, 11)}${String(hour - 2).padStart(2, '0')}:00:00Z`,
    appointmentEndLocal: overrides.appointmentEndLocal ?? endLocal,
    durationMinutes: 30,
    bufferMinutes: 15,
    occupiedUntilUtc: `${start.slice(0, 11)}${String(hour - 2).padStart(2, '0')}:45:00Z`,
    doctor: { id: 'd-1', name: 'Dr. Alpha' },
    service: { id: 's-1', name: 'Checkup' },
    patient: { id: 'p-1', fullName: 'Patient One', phoneE164: '+15550100001' },
    createdAtUtc: '2030-01-01T00:00:00Z',
    version: 1,
    timeZone: 'Africa/Cairo',
    calendarDate: start.slice(0, 10),
    calendarStartLocal: start,
    calendarEndLocal: overrides.appointmentEndLocal ?? endLocal,
    source: 'patient',
    createdByStaffId: null,
    ...overrides,
  };
}

export function page(items: AdminAppointment[], overrides: Partial<AdminAppointmentPage> = {}): AdminAppointmentPage {
  return { from: '2030-01-05', to: '2030-01-11', timeZone: 'Africa/Cairo', items, nextCursor: null, ...overrides };
}
