import { provideHttpClient, withFetch, withInterceptors } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../../../app.routes';
import { provideBrand } from '../../../core/brand/provide-brand';
import { TEST_SESSION, appointment, navigateAs, nextRequest, page, settle } from '../../../testing/admin-testing';
import { adminHttpInterceptor } from '../auth/admin-auth';
import { StaffBookingReceipt } from './staff-booking-api';

/**
 * MVP-010 staff booking on /admin/appointments with mocked HTTP (fictional data). Success only from the server's
 * receipt (by its current status), the same key for a lost-response retry, a new key for any change, and no stale
 * availability answer can win.
 */
describe('staff booking', () => {
  let harness: RouterTestingHarness;
  const http = () => TestBed.inject(HttpTestingController);
  const root = () => harness.fixture.nativeElement as HTMLElement;
  const text = () => root().textContent ?? '';
  const form = () => root().querySelector('dc-staff-booking-form') as HTMLElement;
  const button = (label: string) =>
    [...root().querySelectorAll<HTMLButtonElement>('button')].find((b) => b.textContent?.trim().startsWith(label));
  const isPost = (r: TestRequest) => r.request.url === '/api/admin/appointments' && r.request.method === 'POST';
  const nextPost = () => nextRequest(isPost, 'POST /api/admin/appointments');
  const nextList = () =>
    nextRequest((r) => r.request.url === '/api/admin/appointments' && r.request.method === 'GET', 'GET /api/admin/appointments');
  const nextAvailability = () => nextRequest((r) => r.request.url === '/api/availability', 'GET /api/availability');

  const receipt = (overrides: Partial<StaffBookingReceipt> = {}): StaffBookingReceipt => ({
    reference: 'DC-7KQ2M-X9D4P',
    status: 'confirmed',
    version: 1,
    doctor: { id: 'd-1', name: 'Dr. Alpha' },
    service: { id: 's-1', name: 'Checkup' },
    patient: { id: 'p-9', fullName: 'Fictional Patient', phoneE164: '+15550100901' },
    patientRegistration: 'created',
    enteredNameMatches: true,
    startAtUtc: '2030-01-06T08:00:00Z',
    occupiedUntilUtc: '2030-01-06T08:45:00Z',
    startLocal: '2030-01-06T10:00:00+02:00',
    appointmentEndLocal: '2030-01-06T10:30:00+02:00',
    durationMinutes: 30,
    timeZone: 'Africa/Cairo',
    calendarDate: '2030-01-06',
    source: 'staff',
    createdByStaffId: 'staff-1',
    createdAtUtc: '2030-01-05T10:00:00Z',
    bookingMode: 'regular',
    ...overrides,
  });

  const availability = (date: string, hours: string[]) => ({
    doctorId: 'd-1',
    serviceId: 's-1',
    date,
    timeZone: 'Africa/Cairo',
    bookingWindow: { firstDate: '2030-01-05', lastDate: '2030-01-19' },
    slots: hours.map((h) => ({
      startAtUtc: `${date}T${String(Number(h) - 2).padStart(2, '0')}:00:00Z`,
      endAtUtc: `${date}T${String(Number(h) - 2).padStart(2, '0')}:45:00Z`,
      startLocal: `${date}T${h}:00:00+02:00`,
      endLocal: `${date}T${h}:45:00+02:00`,
    })),
  });

  function fill(selector: string, value: string, event: 'input' | 'change' = 'input') {
    const el = form().querySelector<HTMLInputElement | HTMLSelectElement>(selector);
    expect(el, selector).not.toBeNull();
    el!.value = value;
    el!.dispatchEvent(new Event(event));
  }

  async function click(selector: string) {
    const el = form().querySelector<HTMLElement>(selector);
    expect(el, selector).not.toBeNull();
    el!.click();
    await settle();
  }

  /** Opens the form, picks Dr. Alpha / Checkup on Sunday and answers availability with 10:00 and 11:00. */
  async function openAndChooseSlot(): Promise<TestRequest> {
    button('حجز موعد')!.click();
    await settle();
    const services = await nextRequest((r) => r.request.url === '/api/services', 'GET /api/services');
    services.flush({ items: [{ id: 's-1', name: 'Checkup', durationMinutes: 30, doctorIds: ['d-1'] }, { id: 's-2', name: 'Other', durationMinutes: 20, doctorIds: ['d-2'] }] });
    await settle();
    fill('#staff-date', '2030-01-06', 'change');
    fill('#staff-doctor', 'd-1', 'change');
    await settle();
    expect(form().querySelectorAll('#staff-service option').length).toBe(2); // only the eligible service (+ placeholder)
    fill('#staff-service', 's-1', 'change');
    await settle();
    const slots = await nextAvailability();
    expect(slots.request.params.get('date')).toBe('2030-01-06');
    slots.flush(availability('2030-01-06', ['10', '11']));
    await settle();
    await click('input[name="staff-slot"][value="2030-01-06T08:00:00Z"]');
    fill('#staff-patient-name', '  Fictional Patient ');
    fill('#staff-patient-phone', '+1 555 010-0901');
    await settle();
    return slots;
  }

  async function submit(): Promise<void> {
    form().querySelector<HTMLButtonElement>('button[type="submit"]')!.click();
    await settle();
  }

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
    localStorage.clear();
    sessionStorage.clear();
    await navigateAs(harness, '/admin/appointments', TEST_SESSION);
    for (const doctors of http().match('/api/doctors')) {
      doctors.flush({ items: [{ id: 'd-1', name: 'Dr. Alpha' }, { id: 'd-2', name: 'Dr. Beta' }] });
    }
    (await nextList()).flush(page([appointment({ id: 'a1', startLocal: '2030-01-06T12:00:00+02:00', reference: 'DC-AAAAA-11111' })]));
    await settle();
  });

  afterEach(() => {
    http().match(() => true);
  });

  it('books from real availability, shows the receipt only after the server committed and reloads that day', async () => {
    await openAndChooseSlot();
    await submit();

    const post = await nextPost();
    expect(post.request.body).toEqual({
      patientName: 'Fictional Patient',
      phone: '+15550100901',
      doctorId: 'd-1',
      serviceId: 's-1',
      startAtUtc: '2030-01-06T08:00:00Z',
    });
    expect(post.request.headers.get('Idempotency-Key')).toMatch(/^[A-Za-z0-9_-]{16,100}$/);
    expect(post.request.body).not.toHaveProperty('createdByStaffId');
    expect(text()).not.toContain('تم تأكيد الحجز');
    expect(button('جارٍ الحفظ')?.disabled).toBe(true); // no duplicate submit while in flight
    post.flush(receipt(), { status: 201, statusText: 'Created' });
    await settle();

    expect(text()).toContain('تم تأكيد الحجز');
    expect(text()).toContain('DC-7KQ2M-X9D4P');
    expect(text()).toContain('Fictional Patient');
    expect(text()).toContain('أُضيف مريض جديد');
    const reload = await nextList();
    expect(reload.request.params.get('from')).toBe('2030-01-06');
    expect(reload.request.params.get('to')).toBe('2030-01-06');
    reload.flush(page([appointment({ id: 'a2', startLocal: '2030-01-06T10:00:00+02:00', reference: 'DC-7KQ2M-X9D4P' })], { from: '2030-01-06', to: '2030-01-06' }));
    await settle();
    expect(root().querySelector('dc-appointment-item')?.textContent).toContain('DC-7KQ2M-X9D4P');
    expect(JSON.stringify({ ...localStorage }) + JSON.stringify({ ...sessionStorage })).not.toContain('+15550100901');
  });

  it('says so when an existing patient was linked and the typed name was not saved', async () => {
    await openAndChooseSlot();
    await submit();
    (await nextPost()).flush(
      receipt({ patientRegistration: 'reused', enteredNameMatches: false, patient: { id: 'p-1', fullName: 'Stored Name', phoneE164: '+15550100901' } }),
      { status: 201, statusText: 'Created' },
    );
    await settle();

    expect(text()).toContain('مسجّل لمريض موجود');
    expect(text()).toContain('Stored Name');
    expect(text()).toContain('الاسم الذي كتبته لم يُحفظ');
    expect(text()).not.toContain('أُضيف مريض جديد');
  });

  it('retries a lost response with the SAME key and uses a new key once anything changes', async () => {
    await openAndChooseSlot();
    await submit();
    const first = await nextPost();
    const key = first.request.headers.get('Idempotency-Key');
    first.error(new ProgressEvent('error'), { status: 0, statusText: 'Unknown Error' });
    await settle();
    expect(text()).toContain('لم نتأكد من تسجيل الحجز');
    expect(text()).not.toContain('تم تأكيد الحجز');

    await submit(); // "إعادة المحاولة"
    const retry = await nextPost();
    expect(retry.request.headers.get('Idempotency-Key')).toBe(key);
    retry.flush({ code: 'booking.temporarily_unavailable' }, { status: 503, statusText: 'Service Unavailable' });
    await settle();

    await click('input[name="staff-slot"][value="2030-01-06T09:00:00Z"]'); // a different time: a new attempt
    await submit();
    const changed = await nextPost();
    expect(changed.request.headers.get('Idempotency-Key')).not.toBe(key);
    changed.flush(receipt({ startAtUtc: '2030-01-06T09:00:00Z' }), { status: 201, statusText: 'Created' });
    await settle();
    expect(text()).toContain('تم تأكيد الحجز');
  });

  it('reloads availability and never claims success when the time was taken meanwhile', async () => {
    await openAndChooseSlot();
    await submit();
    (await nextPost()).flush({ code: 'booking.slot_unavailable' }, { status: 409, statusText: 'Conflict' });
    await settle();

    expect(text()).toContain('حُجز هذا الوقت للتو');
    expect(text()).not.toContain('تم تأكيد الحجز');
    const refreshed = await nextAvailability();
    refreshed.flush(availability('2030-01-06', ['11']));
    await settle();
    expect(form().querySelectorAll('input[name="staff-slot"]').length).toBe(1);
    expect(form().querySelector<HTMLInputElement>('input[name="staff-slot"]')!.checked).toBe(false);
  });

  it('reports a replayed booking that is no longer confirmed instead of a new booking', async () => {
    await openAndChooseSlot();
    await submit();
    (await nextPost()).flush(receipt({ status: 'cancelled', version: 2 }), { headers: { 'Idempotent-Replayed': 'true' } });
    await settle();

    expect(text()).not.toContain('تم تأكيد الحجز');
    expect(text()).toContain('هذا الطلب سُجّل سابقًا');
    expect(text()).toContain('ملغى');
  });

  it('cancels a stale availability request when the date changes', async () => {
    button('حجز موعد')!.click();
    await settle();
    (await nextRequest((r) => r.request.url === '/api/services', 'GET /api/services')).flush({
      items: [{ id: 's-1', name: 'Checkup', durationMinutes: 30, doctorIds: ['d-1'] }],
    });
    await settle();
    fill('#staff-date', '2030-01-06', 'change');
    fill('#staff-doctor', 'd-1', 'change');
    await settle();
    fill('#staff-service', 's-1', 'change');
    await settle();
    const stale = await nextAvailability();
    fill('#staff-date', '2030-01-07', 'change');
    await settle();
    const fresh = await nextAvailability();

    expect(stale.cancelled).toBe(true);
    expect(fresh.request.params.get('date')).toBe('2030-01-07');
    fresh.flush(availability('2030-01-07', ['12']));
    await settle();
    expect(form().querySelector('input[name="staff-slot"]')?.getAttribute('value')).toBe('2030-01-07T10:00:00Z');
  });

  it('shows the new booking even when the calendar was filtered to another doctor and an old search', async () => {
    const toolbar = (selector: string, value: string, event: 'input' | 'change') => {
      const el = root().querySelector<HTMLInputElement | HTMLSelectElement>(selector)!;
      el.value = value;
      el.dispatchEvent(new Event(event));
    };
    toolbar('#appointments-doctor', 'd-1', 'change');
    await settle();
    (await nextList()).flush(page([appointment({ id: 'a1', startLocal: '2030-01-06T12:00:00+02:00', reference: 'DC-AAAAA-11111' })]));
    await settle();
    toolbar('#appointments-search', 'DC-AAAAA-11111', 'input'); // an old reference search (server-side filter)
    await settle();
    const searched = await nextList();
    expect(searched.request.params.get('reference')).toBe('DC-AAAAA-11111');
    searched.flush(page([appointment({ id: 'a1', startLocal: '2030-01-06T12:00:00+02:00', reference: 'DC-AAAAA-11111' })]));
    await settle();

    button('حجز موعد')!.click();
    await settle();
    (await nextRequest((r) => r.request.url === '/api/services', 'GET /api/services')).flush({
      items: [{ id: 's-1', name: 'Checkup', durationMinutes: 30, doctorIds: ['d-1'] }, { id: 's-2', name: 'Cleaning', durationMinutes: 30, doctorIds: ['d-2'] }],
    });
    await settle();
    fill('#staff-date', '2030-01-07', 'change');
    fill('#staff-doctor', 'd-2', 'change');
    await settle();
    fill('#staff-service', 's-2', 'change');
    await settle();
    const slots = await nextAvailability();
    expect(slots.request.params.get('doctorId')).toBe('d-2');
    slots.flush({ ...availability('2030-01-07', ['10']), doctorId: 'd-2', serviceId: 's-2' });
    await settle();
    await click('input[name="staff-slot"][value="2030-01-07T08:00:00Z"]');
    fill('#staff-patient-name', 'Fictional Patient');
    fill('#staff-patient-phone', '+15550100901');
    await settle();
    await submit();
    (await nextPost()).flush(
      receipt({ reference: 'DC-BBBBB-22222', doctor: { id: 'd-2', name: 'Dr. Beta' }, service: { id: 's-2', name: 'Cleaning' },
        startAtUtc: '2030-01-07T08:00:00Z', startLocal: '2030-01-07T10:00:00+02:00', appointmentEndLocal: '2030-01-07T10:30:00+02:00', calendarDate: '2030-01-07' }),
      { status: 201, statusText: 'Created' },
    );
    await settle();

    const reload = await nextList();
    expect(reload.request.params.get('doctorId')).toBe('d-2');
    expect(reload.request.params.has('reference')).toBe(false);
    expect(reload.request.params.get('from')).toBe('2030-01-07');
    expect(reload.request.params.get('to')).toBe('2030-01-07');
    reload.flush(page([appointment({ id: 'a2', startLocal: '2030-01-07T10:00:00+02:00', reference: 'DC-BBBBB-22222', doctor: { id: 'd-2', name: 'Dr. Beta' } })],
      { from: '2030-01-07', to: '2030-01-07' }));
    await settle();

    expect(root().querySelector<HTMLSelectElement>('#appointments-doctor')!.value).toBe('d-2');
    expect(root().querySelector<HTMLInputElement>('#appointments-search')!.value).toBe('');
    expect([...root().querySelectorAll('dc-appointment-item')].some((e) => e.textContent?.includes('DC-BBBBB-22222'))).toBe(true);
    expect(text()).toContain('تم تأكيد الحجز');
  });

  it('validates the mandatory name and E.164 mobile before sending anything', async () => {
    await openAndChooseSlot();
    fill('#staff-patient-name', ' ');
    fill('#staff-patient-phone', '0100 555');
    await settle();
    await submit();

    expect(text()).toContain('اكتب اسم المريض');
    expect(text()).toContain('بالصيغة الدولية');
    expect(http().match((r) => r.url === '/api/admin/appointments' && r.method === 'POST').length).toBe(0);
  });
  const nextImmediate = () =>
    nextRequest((r) => r.request.url === '/api/admin/appointments/immediate-slots', 'GET /api/admin/appointments/immediate-slots');
  const immediateSlots = (locals: string[]) => ({
    doctorId: 'd-1',
    serviceId: 's-1',
    date: '2030-01-05',
    timeZone: 'Africa/Cairo',
    serverNowUtc: '2030-01-05T10:00:00Z',
    slots: locals.map((hm) => {
      const [h, m] = hm.split(':');
      const utc = `2030-01-05T${String(Number(h) - 2).padStart(2, '0')}:${m}:00Z`;
      return { startAtUtc: utc, endAtUtc: utc, startLocal: `2030-01-05T${hm}:00+02:00`, endLocal: `2030-01-05T${hm}:00+02:00` };
    }),
  });

  /** Opens the form, picks Dr. Alpha / Checkup, switches to the immediate mode and answers its staff-only preview. */
  async function openImmediate(): Promise<TestRequest> {
    button('حجز موعد')!.click();
    await settle();
    (await nextRequest((r) => r.request.url === '/api/services', 'GET /api/services')).flush({
      items: [{ id: 's-1', name: 'Checkup', durationMinutes: 30, doctorIds: ['d-1'] }],
    });
    await settle();
    fill('#staff-doctor', 'd-1', 'change');
    await settle();
    fill('#staff-service', 's-1', 'change');
    await settle();
    await click('input[name="staff-mode"][value="immediate"]');
    const preview = await nextImmediate();
    expect(preview.request.params.get('doctorId')).toBe('d-1');
    expect(preview.request.params.get('serviceId')).toBe('s-1');
    expect(preview.request.params.has('date')).toBe(false); // today only, decided by the server
    preview.flush(immediateSlots(['12:15', '12:30']));
    await settle();
    return preview;
  }

  it('immediate mode uses the staff-only preview for today, requires a reason and sends the mode and the reason', async () => {
    await openImmediate();

    expect(form().querySelector('#staff-date')).toBeNull();
    expect(form().querySelector('#staff-immediate-date')?.textContent?.trim().length).toBeGreaterThan(0);
    expect(form().textContent).toContain('يتجاوز مهلة الحجز المسبق فقط');
    expect(http().match('/api/availability')).toEqual([]); // never the public endpoint in this mode
    await click('input[name="staff-slot"][value="2030-01-05T10:15:00Z"]');
    fill('#staff-patient-name', 'Fictional Patient');
    fill('#staff-patient-phone', '+15550100901');
    await settle();
    await submit();
    expect(http().match((r) => r.url === '/api/admin/appointments' && r.method === 'POST')).toEqual([]);
    expect(form().textContent).toContain('اكتب سبب الحجز الفوري');
    expect(form().querySelector('#staff-immediate-reason')?.getAttribute('aria-invalid')).toBe('true');

    fill('#staff-immediate-reason', '  Walk-in, doctor free now ');
    await settle();
    await submit();
    const post = await nextPost();
    expect(post.request.body).toEqual({
      patientName: 'Fictional Patient',
      phone: '+15550100901',
      doctorId: 'd-1',
      serviceId: 's-1',
      startAtUtc: '2030-01-05T10:15:00Z',
      immediateBooking: true,
      reason: 'Walk-in, doctor free now',
    });
    post.flush(receipt({ bookingMode: 'immediate', startAtUtc: '2030-01-05T10:15:00Z', startLocal: '2030-01-05T12:15:00+02:00', calendarDate: '2030-01-05' }),
      { status: 201, statusText: 'Created' });
    await settle();

    expect(text()).toContain('تم تأكيد الحجز');
    expect(text()).toContain('حجز فوري من الإدارة');
  });

  it('a lost immediate response retries the identical request with the same key; a new reason or mode is a new attempt', async () => {
    await openImmediate();
    await click('input[name="staff-slot"][value="2030-01-05T10:15:00Z"]');
    fill('#staff-patient-name', 'Fictional Patient');
    fill('#staff-patient-phone', '+15550100901');
    fill('#staff-immediate-reason', 'Walk-in');
    await settle();
    await submit();
    const first = await nextPost();
    const key = first.request.headers.get('Idempotency-Key');
    first.error(new ProgressEvent('error'), { status: 0, statusText: 'Unknown Error' });
    await settle();

    await submit();
    const retry = await nextPost();
    expect(retry.request.headers.get('Idempotency-Key')).toBe(key);
    expect(retry.request.body).toEqual(first.request.body);
    retry.flush({ code: 'booking.temporarily_unavailable' }, { status: 503, statusText: 'Service Unavailable' });
    await settle();

    fill('#staff-immediate-reason', 'Walk-in, urgent pain');
    await settle();
    await submit();
    const changed = await nextPost();
    expect(changed.request.headers.get('Idempotency-Key')).not.toBe(key);
    changed.flush({ code: 'booking.slot_not_bookable' }, { status: 422, statusText: 'Unprocessable Entity' });
    await settle();
    expect(text()).toContain('لم يعد هذا الوقت متاحًا');
    (await nextImmediate()).flush(immediateSlots(['12:30'])); // the stale selection is cleared and the preview reloaded
    await settle();
    expect(form().querySelector<HTMLInputElement>('input[name="staff-slot"]:checked')).toBeNull();

    await click('input[name="staff-mode"][value="regular"]'); // back to normal: public availability, no reason sent
    expect(form().querySelector('#staff-immediate-reason')).toBeNull();
    fill('#staff-date', '2030-01-06', 'change');
    await settle();
    const live = http().match((r) => r.url === '/api/availability').filter((r) => !r.cancelled); // older dates were cancelled
    expect(live.map((r) => r.request.params.get('date'))).toEqual(['2030-01-06']);
    live[0].flush(availability('2030-01-06', ['10']));
    await settle();
    await click('input[name="staff-slot"][value="2030-01-06T08:00:00Z"]');
    await submit();
    const normal = await nextPost();
    expect(normal.request.body).not.toHaveProperty('immediateBooking');
    expect(normal.request.body).not.toHaveProperty('reason');
    expect(normal.request.headers.get('Idempotency-Key')).not.toBe(key);
  });
});
