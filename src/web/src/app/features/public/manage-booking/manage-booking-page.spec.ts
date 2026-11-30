import { Location } from '@angular/common';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../../../app.routes';
import { provideBrand } from '../../../core/brand/provide-brand';
import { ManagedBooking, PatientCancellationResult, normalizeReference } from './manage-booking-api';

/**
 * /manage-booking (MVP-009): reference + phone → OTP → the one verified booking → explicit cancel → server result,
 * through the real router with mocked HTTP. Nothing is confirmed before the server commits; credentials stay in memory.
 */
describe('manage booking page', () => {
  const REFERENCE = 'DC-7KQ2M-X9D4P';
  const PHONE = '+15550100001';
  const TOKEN = 'M'.repeat(43);

  let harness: RouterTestingHarness;
  const http = () => TestBed.inject(HttpTestingController);
  const root = () => harness.routeNativeElement as HTMLElement;
  const text = () => root().textContent ?? '';

  const booking = (overrides: Partial<ManagedBooking> = {}): ManagedBooking => ({
    reference: REFERENCE,
    status: 'confirmed',
    version: 1,
    doctorName: 'Doctor A',
    serviceName: 'Checkup',
    startAtUtc: '2030-01-06T08:00:00Z',
    startLocal: '2030-01-06T10:00:00+02:00',
    appointmentEndLocal: '2030-01-06T10:30:00+02:00',
    durationMinutes: 30,
    timeZone: 'Africa/Cairo',
    canCancel: true,
    cancelBlockedReason: null,
    cancellationDeadlineLocal: '2030-01-06T04:00:00+02:00',
    minimumNoticeHours: 6,
    ...overrides,
  });

  const cancelled: PatientCancellationResult = {
    reference: REFERENCE,
    status: 'cancelled',
    version: 2,
    startAtUtc: '2030-01-06T08:00:00Z',
    startLocal: '2030-01-06T10:00:00+02:00',
    appointmentEndLocal: '2030-01-06T10:30:00+02:00',
    timeZone: 'Africa/Cairo',
    cancelledAtUtc: '2030-01-05T10:02:00Z',
  };

  async function settle(): Promise<void> {
    TestBed.tick();
    await new Promise((resolve) => setTimeout(resolve));
    TestBed.tick();
  }

  function type(selector: string, value: string): void {
    const input = root().querySelector<HTMLInputElement>(selector)!;
    expect(input, selector).not.toBeNull();
    input.value = value;
    input.dispatchEvent(new Event('input'));
  }

  function button(label: RegExp): HTMLButtonElement | undefined {
    return [...root().querySelectorAll<HTMLButtonElement>('button')].find((b) => label.test(b.textContent ?? ''));
  }

  async function press(label: RegExp): Promise<void> {
    const target = button(label);
    expect(target, String(label)).toBeDefined();
    target!.click();
    await settle();
  }

  async function submit(): Promise<void> {
    root().querySelector<HTMLButtonElement>('button[type="submit"]')!.click();
    await settle();
  }

  async function open(manageBooking = true): Promise<void> {
    await harness.navigateByUrl('/manage-booking');
    await settle();
    http().expectOne('/api/booking/capabilities').flush({ onlineBooking: true, manageBooking });
    await settle();
  }

  async function sendAndEnterCode(): Promise<void> {
    type('#manage-reference', ' dc7kq2mx9d4p ');
    type('#manage-phone', '+1 555 010-0001');
    await submit();
    const send = http().expectOne('/api/otp/send');
    expect(send.request.body).toEqual({ phone: PHONE });
    send.flush({ challengeId: 'c-1', expiresAtUtc: '2030-01-05T10:05:00Z', resendAfterSeconds: 60, codeLength: 6 }, { status: 202, statusText: 'Accepted' });
    await settle();
    type('#manage-code', '123456');
    await submit();
  }

  function verifyRequest(): TestRequest {
    const verify = http().expectOne('/api/otp/verify-management');
    expect(verify.request.body).toEqual({ challengeId: 'c-1', code: '123456', bookingReference: REFERENCE });
    return verify;
  }

  async function verifyAndLoad(loaded: ManagedBooking = booking()): Promise<void> {
    await sendAndEnterCode();
    verifyRequest().flush({ managementToken: TOKEN, expiresAtUtc: '2030-01-05T10:15:00Z' });
    await settle();
    const lookup = http().expectOne('/api/manage-booking/lookup');
    expect(lookup.request.body).toEqual({ reference: REFERENCE, managementToken: TOKEN });
    lookup.flush(loaded);
    await settle();
  }

  function cancelRequest(): TestRequest {
    return http().expectOne('/api/manage-booking/cancel');
  }

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [provideRouter(routes), provideBrand(), provideHttpClient(), provideHttpClientTesting()],
    });
    harness = await RouterTestingHarness.create();
    localStorage.clear();
    sessionStorage.clear();
  });

  afterEach(() => {
    http().match(() => true);
  });

  it('normalizes typed references', () => {
    expect(normalizeReference(' dc-7kq2m-x9d4p')).toBe(REFERENCE);
    expect(normalizeReference('DC7KQ2MX9D4P')).toBe(REFERENCE);
    expect(normalizeReference('abc')).toBe('ABC');
  });

  it('fails closed when the server cannot verify phones: no form, no request', async () => {
    await open(false);

    expect(text()).toContain('إدارة الحجز عبر الموقع غير متاحة حاليًا');
    expect(root().querySelector('#manage-phone')).toBeNull();
    expect(root().querySelector('.panel a[href="tel:+201016033698"]')?.textContent).toContain('01016033698');
    expect(root().querySelector('.aside a[href="tel:+201016033698"]')).not.toBeNull();
    http().expectNone('/api/otp/send');
  });

  it('validates reference and phone before sending anything', async () => {
    await open();
    type('#manage-reference', 'DC-12');
    type('#manage-phone', '0100');
    await submit();

    expect(text()).toContain('اكتب رقم الحجز كما ظهر في التأكيد');
    expect(text()).toContain('بالصيغة الدولية');
    http().expectNone('/api/otp/send');
  });

  it('shows only the verified booking, needs explicit confirmation and reports the cancellation from the server answer', async () => {
    await open();
    await verifyAndLoad();

    expect(text()).toContain(REFERENCE);
    expect(text()).toContain('Checkup');
    expect(text()).toContain('Doctor A');
    expect(text()).toContain('10:00–10:30');
    expect(text()).toContain('04:00');
    expect(button(/تغيير|إعادة جدولة|تعديل الموعد/)).toBeUndefined(); // no patient reschedule

    await press(/^\s*إلغاء الموعد\s*$/);
    http().expectNone('/api/manage-booking/cancel'); // the first click only asks
    expect(text()).toContain('هل تريد إلغاء هذا الموعد؟');

    await press(/نعم، ألغِ الموعد/);
    const request = cancelRequest();
    expect(request.request.body).toEqual({ reference: REFERENCE, managementToken: TOKEN, expectedVersion: 1 });
    expect(request.request.headers.get('Idempotency-Key')).toMatch(/^[A-Za-z0-9_-]{16,100}$/);
    expect(text()).not.toContain('تم إلغاء موعدك');
    expect(button(/جارٍ الإلغاء/)?.disabled).toBe(true); // no duplicate submit while in flight
    request.flush(cancelled);
    await settle();

    expect(text()).toContain('تم إلغاء موعدك');
    expect(TestBed.inject(Location).path()).toBe('/manage-booking');
    expect(JSON.stringify({ ...localStorage }) + JSON.stringify({ ...sessionStorage }) + document.cookie).not.toContain(TOKEN);
    expect(JSON.stringify({ ...localStorage }) + JSON.stringify({ ...sessionStorage })).not.toContain(PHONE);
  });

  it('keeps the same Idempotency-Key when retrying after a lost response, and only then confirms', async () => {
    await open();
    await verifyAndLoad();
    await press(/^\s*إلغاء الموعد\s*$/);
    await press(/نعم، ألغِ الموعد/);
    const first = cancelRequest();
    const key = first.request.headers.get('Idempotency-Key');
    first.error(new ProgressEvent('error'), { status: 0, statusText: 'Unknown Error' });
    await settle();

    expect(text()).toContain('لم نتأكد من تسجيله');
    expect(text()).not.toContain('تم إلغاء موعدك');
    await press(/إعادة محاولة الإلغاء/);
    const retry = cancelRequest();
    expect(retry.request.headers.get('Idempotency-Key')).toBe(key);
    retry.flush(cancelled, { headers: { 'Idempotent-Replayed': 'true' } });
    await settle();

    expect(text()).toContain('تم إلغاء موعدك');
  });

  it('reloads instead of confirming when the appointment changed meanwhile (412)', async () => {
    await open();
    await verifyAndLoad();
    await press(/^\s*إلغاء الموعد\s*$/);
    await press(/نعم، ألغِ الموعد/);
    cancelRequest().flush({ code: 'booking.appointment_version_mismatch' }, { status: 412, statusText: 'Precondition Failed' });
    await settle();
    http().expectOne('/api/manage-booking/lookup').flush(booking({ status: 'checked_in', version: 2, canCancel: false, cancelBlockedReason: 'status' }));
    await settle();

    expect(text()).not.toContain('تم إلغاء موعدك');
    expect(text()).toContain('تغيّر هذا الموعد بعد عرضه');
    expect(text()).toContain('تم تسجيل الحضور');
    expect(button(/^\s*إلغاء الموعد\s*$/)).toBeUndefined();
  });

  it('explains the six-hour rule from the server and offers no cancel button', async () => {
    await open();
    await verifyAndLoad(booking({ canCancel: false, cancelBlockedReason: 'notice' }));

    expect(text()).toContain('قبل أقل من 6 ساعات');
    expect(button(/^\s*إلغاء الموعد\s*$/)).toBeUndefined();
  });

  it('handles a late cancellation refused by the server (422) without claiming success', async () => {
    await open();
    await verifyAndLoad();
    await press(/^\s*إلغاء الموعد\s*$/);
    await press(/نعم، ألغِ الموعد/);
    cancelRequest().flush({ code: 'booking.cancellation_notice_passed', minimumNoticeHours: 6 }, { status: 422, statusText: 'Unprocessable Entity' });
    await settle();
    http().expectOne('/api/manage-booking/lookup').flush(booking({ canCancel: false, cancelBlockedReason: 'notice' }));
    await settle();

    expect(text()).toContain('انتهت مهلة الإلغاء');
    expect(text()).not.toContain('تم إلغاء موعدك');
  });

  it('answers a non-matching booking generically and forgets the verification', async () => {
    await open();
    await sendAndEnterCode();
    verifyRequest().flush({ managementToken: TOKEN, expiresAtUtc: '2030-01-05T10:15:00Z' });
    await settle();
    http().expectOne('/api/manage-booking/lookup').flush({ code: 'booking.manage_booking_not_found' }, { status: 404, statusText: 'Not Found' });
    await settle();

    expect(text()).toContain('لم نجد حجزًا بهذا الرقم');
    expect(root().querySelector('#manage-reference')).not.toBeNull(); // back to the first step
  });

  it('shows wrong and expired codes', async () => {
    await open();
    await sendAndEnterCode();
    verifyRequest().flush({ code: 'otp.code_incorrect', attemptsRemaining: 2 }, { status: 400, statusText: 'Bad Request' });
    await settle();
    expect(text()).toContain('المحاولات المتبقية: 2');

    await submit();
    verifyRequest().flush({ code: 'otp.challenge_unavailable' }, { status: 422, statusText: 'Unprocessable Entity' });
    await settle();
    expect(text()).toContain('اطلب رمزًا جديدًا');
    http().expectNone('/api/manage-booking/lookup');
  });

  it('ignores a verification answer that arrives after the patient went back to change the details', async () => {
    await open();
    await sendAndEnterCode();
    const pending = verifyRequest();
    await press(/تعديل البيانات/);
    pending.flush({ managementToken: TOKEN, expiresAtUtc: '2030-01-05T10:15:00Z' });
    await settle();

    http().expectNone('/api/manage-booking/lookup');
    expect(root().querySelector('#manage-reference')).not.toBeNull();
  });

  it('reports an unavailable provider when sending the code', async () => {
    await open();
    type('#manage-reference', REFERENCE);
    type('#manage-phone', PHONE);
    await submit();
    http().expectOne('/api/otp/send').flush({ code: 'otp.unavailable' }, { status: 503, statusText: 'Service Unavailable' });
    await settle();

    expect(text()).toContain('التحقق من رقم الهاتف غير متاح حاليًا');
  });

  it('drops everything when the patient navigates away', async () => {
    await open();
    await verifyAndLoad();
    await harness.navigateByUrl('/');
    await settle();
    http().match('/api/booking/capabilities'); // the home page's own availability check
    await open();

    expect(root().querySelector('.details')).toBeNull();
    expect(text()).not.toContain('Checkup');
    expect((root().querySelector('#manage-reference') as HTMLInputElement).value).toBe('');
    expect((root().querySelector('#manage-phone') as HTMLInputElement).value).toBe('');
  });
});
