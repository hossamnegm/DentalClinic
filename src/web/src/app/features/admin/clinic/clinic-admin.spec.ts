import { provideHttpClient, withFetch, withInterceptors } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../../../app.routes';
import { provideBrand } from '../../../core/brand/provide-brand';
import { TEST_SESSION, navigateAs, nextRequest, settle } from '../../../testing/admin-testing';
import { FABRICATED_FACT_PATTERN, headingOutlineProblem } from '../../../testing/page-checks';
import { adminHttpInterceptor } from '../auth/admin-auth';
import { AdminDoctor, AdminService, DoctorSchedule } from './clinic-admin-api';

/** Clinic configuration pages against mocked HTTP: the server decides; versions, keys and confirmations are sent. */
describe('clinic admin pages', () => {
  let harness: RouterTestingHarness;
  const http = () => TestBed.inject(HttpTestingController);
  const root = () => harness.fixture.nativeElement as HTMLElement;
  const text = () => root().textContent ?? '';
  const query = <T extends Element = HTMLElement>(selector: string) => root().querySelector<T>(selector);
  const buttons = () => [...root().querySelectorAll<HTMLButtonElement>('button')];
  const button = (label: string) => buttons().find((b) => b.textContent?.trim() === label)!;
  const req = (method: string, url: string) => nextRequest((r) => r.request.method === method && r.request.url === url, `${method} ${url}`);
  const conflict = { status: 409, statusText: 'Conflict' };

  const DOCTOR: AdminDoctor = { id: 'd-1', name: 'Dr. Fictional', isActive: true, version: 3, serviceIds: ['s-1'] };
  const SERVICE: AdminService = { id: 's-1', name: 'Checkup', durationMinutes: 30, bufferMinutes: 15, price: null, isActive: true, version: 2, doctorIds: ['d-1'] };
  const SERVICE_2: AdminService = { ...SERVICE, id: 's-2', name: 'Cleaning', doctorIds: [] };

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

  async function openDoctors(): Promise<void> {
    await navigateAs(harness, '/admin/doctors', TEST_SESSION);
    (await req('GET', '/api/admin/doctors')).flush({ items: [DOCTOR] });
    (await req('GET', '/api/admin/services')).flush({ items: [SERVICE, SERVICE_2] });
    await settle();
  }

  async function answerReload(): Promise<void> {
    (await req('GET', '/api/admin/doctors')).flush({ items: [DOCTOR] });
    (await req('GET', '/api/admin/services')).flush({ items: [SERVICE, SERVICE_2] });
    await settle();
  }

  const type = async (selector: string, value: string) => {
    const input = query<HTMLInputElement>(selector)!;
    input.value = value;
    input.dispatchEvent(new Event('input'));
    await settle();
  };

  it('doctors: real list, sound headings, create with an idempotency key, empty name never sent', async () => {
    await openDoctors();
    expect(text()).toContain('Dr. Fictional');
    expect(headingOutlineProblem(root())).toBeNull();
    expect(text()).not.toMatch(FABRICATED_FACT_PATTERN);

    button('إضافة').click();
    await settle();
    expect(query('[role="alert"]')?.textContent).toContain('اكتب اسم الطبيب');
    expect(http().match((r) => r.method === 'POST')).toEqual([]);

    await type('#new-doctor-name', 'Dr. New');
    expect(text()).toContain('تغييرات غير محفوظة');
    button('إضافة').click();
    const post = await req('POST', '/api/admin/doctors');
    expect(post.request.body).toEqual({ name: 'Dr. New' });
    expect(post.request.headers.get('Idempotency-Key')).toMatch(/^[A-Za-z0-9-]{16,}$/);
    post.flush({ ...DOCTOR, id: 'd-2', name: 'Dr. New' }, { status: 201, statusText: 'Created' });
    await answerReload();
    expect(query('[role="status"]')?.textContent).toContain('تمت إضافة الطبيب');
  });

  it('doctors: deactivation needs a confirmation, sends the version and explains a booking conflict with references', async () => {
    await openDoctors();
    button('إيقاف الطبيب').click();
    await settle();
    expect(http().match((r) => r.method === 'POST')).toEqual([]); // nothing sent before confirming
    button('تأكيد الإيقاف').click();
    const post = await req('POST', '/api/admin/doctors/d-1/deactivate');
    expect(post.request.body).toEqual({ expectedVersion: 3 });
    post.flush({ code: 'clinic.change_affects_bookings', affectedAppointments: 2, references: ['DC-AAAAA-11111', 'DC-AAAAA-22222'] }, conflict);
    await settle();

    const alert = query('[role="alert"]')!;
    expect(alert.textContent).toContain('ألغِ هذه المواعيد أو انقلها أولًا');
    expect(alert.textContent).toContain('DC-AAAAA-22222');
    expect(alert.querySelector('a')?.getAttribute('href')).toBe('/admin/appointments');
    expect(query('[role="status"]')).toBeNull(); // no fake success
  });

  it('doctors: assigning a service is a PUT and removing one a DELETE', async () => {
    await openDoctors();
    const boxes = [...root().querySelectorAll<HTMLInputElement>('input[type="checkbox"]')];
    expect(boxes.map((b) => b.checked)).toEqual([true, false]);

    boxes[1].click();
    (await req('PUT', '/api/admin/doctors/d-1/services/s-2')).flush({ ...DOCTOR, serviceIds: ['s-1', 's-2'] });
    await answerReload();
    query<HTMLInputElement>('input[type="checkbox"]')!.click();
    (await req('DELETE', '/api/admin/doctors/d-1/services/s-1')).flush({ ...DOCTOR, serviceIds: [] });
    await answerReload();
  });

  it('services: editing length warns that booked visits keep theirs, sends the version and reports the server count; 412 offers reload', async () => {
    await navigateAs(harness, '/admin/services', TEST_SESSION);
    (await req('GET', '/api/admin/services')).flush({ items: [SERVICE] });
    (await req('GET', '/api/admin/doctors')).flush({ items: [DOCTOR] });
    await settle();
    expect(text()).toContain('Dr. Fictional');

    button('تعديل').click();
    await settle();
    await type('#service-duration', '45');
    expect(query('[role="note"]')?.textContent).toContain('المواعيد المحجوزة تحتفظ بمدتها');
    button('حفظ التعديلات').click();
    const put = await req('PUT', '/api/admin/services/s-1');
    expect(put.request.body).toEqual({ name: 'Checkup', durationMinutes: 45, bufferMinutes: 15, price: null, expectedVersion: 2 });
    put.flush({ service: { ...SERVICE, durationMinutes: 45, version: 3 }, upcomingAppointmentsWithOtherLength: 4 });
    (await req('GET', '/api/admin/services')).flush({ items: [{ ...SERVICE, durationMinutes: 45, version: 3 }] });
    (await req('GET', '/api/admin/doctors')).flush({ items: [DOCTOR] });
    await settle();
    expect(query('[role="status"]')?.textContent).toContain('4 موعدًا قادمًا محجوزًا بمدة مختلفة');

    // Reverting the length: the server says 0 bookings differ, so the UI must not claim any cannot be moved.
    button('تعديل').click();
    await settle();
    await type('#service-duration', '30');
    button('حفظ التعديلات').click();
    (await req('PUT', '/api/admin/services/s-1')).flush({ service: { ...SERVICE, version: 4 }, upcomingAppointmentsWithOtherLength: 0 });
    (await req('GET', '/api/admin/services')).flush({ items: [{ ...SERVICE, version: 4 }] });
    (await req('GET', '/api/admin/doctors')).flush({ items: [DOCTOR] });
    await settle();
    expect(query('[role="status"]')?.textContent?.trim()).toBe('تم حفظ الخدمة.');
    expect(text()).not.toContain('لا يمكن نقله');

    button('تعديل').click();
    await settle();
    await type('#service-name', 'Checkup v2');
    button('حفظ التعديلات').click();
    (await req('PUT', '/api/admin/services/s-1')).flush({ code: 'clinic.version_mismatch' }, { status: 412, statusText: 'Precondition Failed' });
    await settle();
    expect(query('[role="alert"]')?.textContent).toContain('غيّر شخص آخر');
    expect(button('إعادة التحميل')).toBeDefined();
  });

  describe('schedule', () => {
    const schedule = (doctor: AdminDoctor): DoctorSchedule => ({
      doctor,
      workingHours: [
        { id: 'h-1', weekday: 0, start: '10:00', end: '12:00', version: 1 },
        { id: 'h-2', weekday: 0, start: '14:00', end: '17:00', version: 4 },
      ],
      closures: [{ id: 'c-1', date: '2030-01-13', start: null, end: null, note: 'Fictional', version: 1 }],
    });

    async function openSchedule(): Promise<TestRequest> {
      await navigateAs(harness, '/admin/doctors/d-1/schedule', TEST_SESSION);
      return req('GET', '/api/admin/doctors/d-1/schedule');
    }

    it('shows split shifts per weekday and full-day closures; deleting needs confirmation and sends the version', async () => {
      (await openSchedule()).flush(schedule(DOCTOR));
      await settle();

      expect(text()).toContain('جدول Dr. Fictional');
      expect(root().querySelectorAll('.week > li')[0].querySelectorAll('.period').length).toBe(2);
      expect(text()).toContain('اليوم كله');
      expect(headingOutlineProblem(root())).toBeNull();

      buttons().filter((b) => b.textContent?.trim() === 'حذف')[1].click();
      await settle();
      expect(http().match((r) => r.method === 'DELETE')).toEqual([]);
      button('تأكيد الحذف').click();
      const del = await req('DELETE', '/api/admin/doctors/d-1/working-hours/h-2');
      expect(del.request.params.get('expectedVersion')).toBe('4');
      del.flush(null, { status: 204, statusText: 'No Content' });
      (await req('GET', '/api/admin/doctors/d-1/schedule')).flush(schedule(DOCTOR));
      await settle();
    });

    it('validates hours locally, posts new hours with a key and reuses it only for the same attempt', async () => {
      (await openSchedule()).flush(schedule(DOCTOR));
      await settle();

      await type('#hours-start', '18:00');
      await type('#hours-end', '17:00');
      button('حفظ الفترة').click();
      await settle();
      expect(query('[role="alert"]')?.textContent).toContain('النهاية بعد البداية');

      await type('#hours-end', '20:00');
      button('حفظ الفترة').click();
      const first = await req('POST', '/api/admin/doctors/d-1/working-hours');
      expect(first.request.body).toEqual({ weekday: 0, start: '18:00', end: '20:00' });
      const key = first.request.headers.get('Idempotency-Key');
      first.error(new ProgressEvent('error'));
      await settle();
      button('حفظ الفترة').click();
      const retry = await req('POST', '/api/admin/doctors/d-1/working-hours');
      expect(retry.request.headers.get('Idempotency-Key')).toBe(key);
      retry.flush({ code: 'clinic.working_hours_overlap' }, conflict);
      await settle();
      expect(query('[role="alert"]')?.textContent).toContain('تتداخل مع فترة عمل أخرى');
    });

    it('adds a partial closure with times and refuses an overlapping one with the server message', async () => {
      (await openSchedule()).flush(schedule(DOCTOR));
      await settle();

      const date = query<HTMLInputElement>('#closure-date')!;
      date.value = '2030-01-06';
      date.dispatchEvent(new Event('change'));
      query<HTMLInputElement>('input[type="checkbox"]')!.click(); // not the whole day
      await settle();
      await type('#closure-start', '11:00');
      await type('#closure-end', '11:30');
      button('حفظ الإغلاق').click();
      const post = await req('POST', '/api/admin/doctors/d-1/closures');
      expect(post.request.body).toEqual({ date: '2030-01-06', start: '11:00', end: '11:30', note: null });
      post.flush({ code: 'clinic.closure_overlap' }, conflict);
      await settle();
      expect(query('[role="alert"]')?.textContent).toContain('يتداخل مع إغلاق آخر');
    });

    it('a slower response for a previous doctor never replaces the current doctor', async () => {
      const first = await openSchedule();
      const navigation = harness.navigateByUrl('/admin/doctors/d-2/schedule');
      const second = await req('GET', '/api/admin/doctors/d-2/schedule');
      second.flush(schedule({ ...DOCTOR, id: 'd-2', name: 'Dr. Current' }));
      await navigation;
      await settle();
      first.flush(schedule({ ...DOCTOR, name: 'Dr. Stale' }));
      await settle();

      expect(text()).toContain('Dr. Current');
      expect(text()).not.toContain('Dr. Stale');
    });
  });
});
