import { provideHttpClient, withFetch, withInterceptors } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../../../app.routes';
import { provideBrand } from '../../../core/brand/provide-brand';
import { TEST_SESSION, appointment, navigateAs, nextRequest, page, settle } from '../../../testing/admin-testing';
import { adminHttpInterceptor } from '../auth/admin-auth';
import { AdminAppointmentDetail } from './admin-appointments-api';

/** Staff actions in the appointment dialog against mocked HTTP: the server decides, the UI never fakes success. */
describe('appointment detail dialog', () => {
  let harness: RouterTestingHarness;
  const http = () => TestBed.inject(HttpTestingController);
  const root = () => harness.fixture.nativeElement as HTMLElement;
  const query = <T extends Element = HTMLElement>(selector: string) => root().querySelector<T>(selector);
  const buttons = () => [...root().querySelectorAll<HTMLButtonElement>('dialog button')];
  const button = (label: string) => buttons().find((b) => b.textContent?.includes(label))!;
  const ITEM = appointment({ id: 'a1', startLocal: '2030-01-06T10:00:00+02:00', reference: 'DC-AAAAA-11111' });
  const URL = '/api/admin/appointments/DC-AAAAA-11111';

  const detail = (overrides: Partial<AdminAppointmentDetail> = {}): AdminAppointmentDetail => ({
    ...ITEM,
    history: [],
    allowedActions: ['checked_in', 'cancel', 'reschedule'],
    ...overrides,
  });

  beforeAll(() => {
    // jsdom does not implement modal dialogs.
    const proto = HTMLDialogElement.prototype as HTMLDialogElement & { showModal: () => void; close: () => void };
    proto.showModal ??= function (this: HTMLDialogElement) {
      this.setAttribute('open', '');
    };
    proto.close = function (this: HTMLDialogElement) {
      this.removeAttribute('open');
      this.dispatchEvent(new Event('close'));
    };
  });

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
    await navigateAs(harness, '/admin/appointments', TEST_SESSION);
    for (const doctors of http().match('/api/doctors')) doctors.flush({ items: [] });
    (await nextRequest((r) => r.request.url === '/api/admin/appointments', 'list')).flush(page([ITEM]));
    await settle();
    query<HTMLButtonElement>('dc-appointment-item button.details')!.click();
    (await nextRequest((r) => r.request.url === URL, 'detail')).flush(detail());
    await settle();
  });

  async function command(action: string): Promise<TestRequest> {
    return nextRequest((r) => r.request.url === `${URL}/${action}`, `POST ${action}`);
  }

  it('shows the server state and only the allowed actions', () => {
    expect(query('dialog')?.hasAttribute('open')).toBe(true);
    expect(query('dialog')?.textContent).toContain('مؤكَّد');
    expect(buttons().map((b) => b.textContent?.trim())).toEqual(
      expect.arrayContaining(['تسجيل الحضور', 'نقل الموعد', 'إلغاء الموعد']),
    );
    expect(button('بدء العلاج')).toBeUndefined();
  });

  it('check-in sends the loaded version with an idempotency key, then reloads list and detail from the server', async () => {
    button('تسجيل الحضور').click();
    const post = await command('status');

    expect(post.request.method).toBe('POST');
    expect(post.request.body).toEqual({ status: 'checked_in', expectedVersion: 1 });
    expect(post.request.headers.get('Idempotency-Key')).toMatch(/^[A-Za-z0-9-]{16,}$/);
    post.flush({ reference: ITEM.reference, status: 'checked_in', version: 2 });
    (await nextRequest((r) => r.request.url === '/api/admin/appointments', 'list reload')).flush(page([{ ...ITEM, status: 'checked_in', version: 2 }]));
    (await nextRequest((r) => r.request.url === URL, 'detail reload')).flush(detail({ status: 'checked_in', version: 2, allowedActions: ['in_progress', 'cancel'] }));
    await settle();

    expect(query('dialog [role="status"]')?.textContent).toContain('تم تحديث حالة الموعد');
    expect(button('بدء العلاج')).toBeDefined();
  });

  it('cancellation needs an explicit confirmation and a reason', async () => {
    button('إلغاء الموعد').click();
    await settle();
    button('تأكيد الإلغاء').click();
    await settle();
    expect(query('dialog [role="alert"]')?.textContent).toContain('اكتب سبب الإلغاء');
    expect(http().match((r) => r.url.endsWith('/cancel'))).toEqual([]);

    const reason = query<HTMLTextAreaElement>('#cancel-reason')!;
    reason.value = 'Patient called';
    reason.dispatchEvent(new Event('input'));
    button('تأكيد الإلغاء').click();
    const post = await command('cancel');

    expect(post.request.body).toEqual({ reason: 'Patient called', expectedVersion: 1 });
    post.flush({ status: 'cancelled', version: 2 });
  });

  it('a stale version shows the conflict and offers a reload, without pretending it worked', async () => {
    button('تسجيل الحضور').click();
    (await command('status')).flush({ code: 'booking.appointment_version_mismatch' }, { status: 412, statusText: 'Precondition Failed' });
    await settle();

    expect(query('dialog [role="alert"]')?.textContent).toContain('غيّر شخص آخر هذا الموعد');
    expect(query('dialog [role="status"]')).toBeNull();
    button('إعادة تحميل الموعد').click();
    (await nextRequest((r) => r.request.url === URL, 'reload')).flush(detail({ status: 'cancelled', version: 2, allowedActions: [] }));
    await settle();
    expect(query('dialog')?.textContent).toContain('ملغى');
    expect(query('dialog')?.textContent).toContain('لا توجد إجراءات متاحة');
  });

  it('retrying the same attempt after a network error reuses its idempotency key', async () => {
    button('تسجيل الحضور').click();
    const first = await command('status');
    const key = first.request.headers.get('Idempotency-Key');
    first.error(new ProgressEvent('error'));
    await settle();

    button('تسجيل الحضور').click();
    const retry = await command('status');

    expect(retry.request.headers.get('Idempotency-Key')).toBe(key);
    retry.flush({ status: 'checked_in', version: 2 });
  });

  it('reschedule offers only server slots and refreshes them after a slot conflict', async () => {
    button('نقل الموعد').click();
    const options = await nextRequest((r) => r.request.url === `${URL}/reschedule-options`, 'options');
    expect(options.request.params.get('date')).toBe('2030-01-06');
    const slots = {
      reference: ITEM.reference,
      version: 1,
      date: '2030-01-06',
      timeZone: 'Africa/Cairo',
      bookingWindow: { firstDate: '2030-01-05', lastDate: '2030-01-19' },
      slots: [{ startAtUtc: '2030-01-06T09:00:00Z', endAtUtc: '2030-01-06T09:45:00Z', startLocal: '2030-01-06T11:00:00+02:00', endLocal: '2030-01-06T11:45:00+02:00' }],
    };
    options.flush(slots);
    await settle();

    const radio = query<HTMLInputElement>('input[name="new-start"]')!;
    expect(radio.closest('label')?.textContent).toContain('11:00');
    radio.click();
    const reason = query<HTMLTextAreaElement>('#reschedule-reason')!;
    reason.value = 'Doctor asked';
    reason.dispatchEvent(new Event('input'));
    await settle();
    button('تأكيد النقل').click();
    const post = await command('reschedule');
    expect(post.request.body).toEqual({ startAtUtc: '2030-01-06T09:00:00Z', reason: 'Doctor asked', expectedVersion: 1 });
    post.flush({ code: 'booking.slot_unavailable' }, { status: 409, statusText: 'Conflict' });
    await settle();

    expect(query('dialog [role="alert"]')?.textContent).toContain('هذا الوقت لم يعد متاحًا');
    (await nextRequest((r) => r.request.url === `${URL}/reschedule-options`, 'options refresh')).flush({ ...slots, slots: [] });
    await settle();
    expect(query('dialog')?.textContent).toContain('لا توجد أوقات متاحة');
  });

  const optionsFor = (date: string, utc: string, local: string) => ({
    reference: ITEM.reference,
    version: 1,
    date,
    timeZone: 'Africa/Cairo',
    bookingWindow: { firstDate: '2030-01-05', lastDate: '2030-01-19' },
    slots: [{ startAtUtc: utc, endAtUtc: utc, startLocal: local, endLocal: local }],
  });
  const optionsRequest = (date: string) =>
    nextRequest((r) => r.request.url === `${URL}/reschedule-options` && r.request.params.get('date') === date, `options ${date}`);
  const pickDate = async (date: string) => {
    await settle(); // render the reschedule form first
    const input = query<HTMLInputElement>('#reschedule-date')!;
    input.value = date;
    input.dispatchEvent(new Event('change'));
    await settle();
  };
  const shownSlots = () => [...root().querySelectorAll<HTMLInputElement>('input[name="new-start"]')].map((i) => i.value);

  it('slots of an older date arriving after the newer date never replace them, and only the newer date can be booked', async () => {
    button('نقل الموعد').click();
    const dateA = await optionsRequest('2030-01-06'); // initial date A, still in flight
    await pickDate('2030-01-07'); // staff switches to date B
    const dateB = await optionsRequest('2030-01-07');

    dateB.flush(optionsFor('2030-01-07', '2030-01-07T09:00:00Z', '2030-01-07T11:00:00+02:00'));
    await settle();
    dateA.flush(optionsFor('2030-01-06', '2030-01-06T09:00:00Z', '2030-01-06T11:00:00+02:00')); // stale, arrives last
    await settle();

    expect(query<HTMLInputElement>('#reschedule-date')!.value).toBe('2030-01-07');
    expect(shownSlots()).toEqual(['2030-01-07T09:00:00Z']);
    expect(query('dialog fieldset .dc-skeleton')).toBeNull(); // loading state belongs to B, already done
    query<HTMLInputElement>('input[name="new-start"]')!.click();
    const reason = query<HTMLTextAreaElement>('#reschedule-reason')!;
    reason.value = 'Move to B';
    reason.dispatchEvent(new Event('input'));
    await settle();
    button('تأكيد النقل').click();
    const post = await command('reschedule');
    expect(post.request.body).toEqual({ startAtUtc: '2030-01-07T09:00:00Z', reason: 'Move to B', expectedVersion: 1 });
    post.flush({ status: 'confirmed', version: 2 });
  });

  it('a stale failure does not overwrite the current success, and changing the date clears the old selection', async () => {
    button('نقل الموعد').click();
    const dateA = await optionsRequest('2030-01-06');
    dateA.flush(optionsFor('2030-01-06', '2030-01-06T09:00:00Z', '2030-01-06T11:00:00+02:00'));
    await settle();
    query<HTMLInputElement>('input[name="new-start"]')!.click();
    await settle();

    await pickDate('2030-01-08');
    const dateC = await optionsRequest('2030-01-08');
    expect(shownSlots()).toEqual([]); // A's slots and selection are gone while C loads
    await pickDate('2030-01-07');
    const dateB = await optionsRequest('2030-01-07');
    dateB.flush(optionsFor('2030-01-07', '2030-01-07T09:00:00Z', '2030-01-07T11:00:00+02:00'));
    await settle();
    dateC.flush({ code: 'admin.invalid_appointment_query' }, { status: 400, statusText: 'Bad Request' }); // stale error
    await settle();

    expect(shownSlots()).toEqual(['2030-01-07T09:00:00Z']);
    expect(query('dialog [role="alert"]')).toBeNull();
    expect(query<HTMLInputElement>('input[name="new-start"]')!.checked).toBe(false);
  });

  it('closing the dialog drops the private detail', async () => {
    button('إغلاق').click();
    await settle();

    expect(query('dialog')?.hasAttribute('open')).toBe(false);
    expect(query('dialog')?.textContent).not.toContain('+15550100001');
  });
  /** Closes the dialog and opens the same appointment again with another server answer. */
  async function reopen(overrides: Partial<AdminAppointmentDetail>): Promise<void> {
    button('إغلاق').click();
    await settle();
    query<HTMLButtonElement>('dc-appointment-item button.details')!.click();
    (await nextRequest((r) => r.request.url === URL, 'detail')).flush(detail(overrides));
    await settle();
  }

  it('No-show is offered only when the server allows it, needs an explicit confirmation and keeps the time reserved', async () => {
    await reopen({ allowedActions: ['checked_in', 'cancel', 'no_show'], noShowAllowedFromUtc: '2030-01-06T08:15:00Z' });
    button('تسجيل عدم الحضور').click();
    await settle();

    expect(http().match((r) => r.url.endsWith('/status'))).toEqual([]); // nothing sent before the confirmation
    expect(query('dialog')?.textContent).toContain('سيبقى وقت هذا الموعد محجوزًا');
    expect(query('dialog')?.textContent).toContain('لا يمكن التراجع');
    button('تأكيد عدم الحضور').click();
    const post = await command('status');

    expect(post.request.body).toEqual({ status: 'no_show', expectedVersion: 1 });
    expect(post.request.headers.get('Idempotency-Key')).toMatch(/^[A-Za-z0-9-]{16,}$/);
    post.flush({ reference: ITEM.reference, status: 'no_show', version: 2 });
    (await nextRequest((r) => r.request.url === '/api/admin/appointments', 'list reload')).flush(page([{ ...ITEM, status: 'no_show', version: 2 }]));
    (await nextRequest((r) => r.request.url === URL, 'detail reload')).flush(detail({ status: 'no_show', version: 2, allowedActions: [] }));
    await settle();

    expect(query('dialog [role="status"]')?.textContent).toContain('بقي وقت الموعد محجوزًا');
    expect(query('dialog')?.textContent).toContain('لم يحضر');
    expect(query('dialog')?.textContent).toContain('لا توجد إجراءات متاحة');
  });

  it('before the grace the dialog has no No-show action, says when it becomes possible and can ask the server again', async () => {
    await reopen({ allowedActions: ['checked_in', 'cancel'], noShowAllowedFromUtc: '2030-01-06T08:15:00Z' }); // started: no reschedule

    expect(buttons().some((b) => b.textContent?.trim() === 'تسجيل عدم الحضور')).toBe(false);
    expect(query('#no-show-pending')?.textContent).toContain('10:15');
    button('تحديث').click();
    (await nextRequest((r) => r.request.url === URL, 'refresh')).flush(detail({ allowedActions: ['checked_in', 'cancel', 'no_show'], noShowAllowedFromUtc: '2030-01-06T08:15:00Z' }));
    await settle();
    expect(button('تسجيل عدم الحضور')).toBeDefined();
    expect(query('#no-show-pending')).toBeNull();
  });

  it('a too-early answer from the server is shown and offers a reload, never a fake success', async () => {
    await reopen({ allowedActions: ['checked_in', 'cancel', 'no_show'], noShowAllowedFromUtc: '2030-01-06T08:15:00Z' });
    button('تسجيل عدم الحضور').click();
    await settle();
    const note = query<HTMLTextAreaElement>('#no-show-reason')!;
    note.value = 'Called twice, no answer';
    note.dispatchEvent(new Event('input'));
    button('تأكيد عدم الحضور').click();
    const post = await command('status');
    expect(post.request.body).toEqual({ status: 'no_show', reason: 'Called twice, no answer', expectedVersion: 1 });
    post.flush({ code: 'booking.no_show_grace_not_elapsed' }, { status: 409, statusText: 'Conflict' });
    await settle();

    expect(query('dialog [role="alert"]')?.textContent).toContain('قبل مرور 15 دقيقة');
    expect(query('dialog [role="status"]')).toBeNull();
    expect(button('إعادة تحميل الموعد')).toBeDefined();
  });

  it('a future confirmed appointment shows no No-show hint, and an immediate staff booking shows its mode and reason', async () => {
    expect(query('#no-show-pending')).toBeNull(); // the default detail can still be rescheduled: it has not started
    await reopen({ source: 'staff', staffBookingMode: 'immediate', immediateBookingReason: 'Walk-in, doctor free now', allowedActions: [] });

    expect(query('dialog')?.textContent).toContain('حجز فوري من الإدارة');
    expect(query('dialog')?.textContent).toContain('Walk-in, doctor free now');
  });
});
