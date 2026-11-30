import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../../../../app.routes';
import { provideBrand } from '../../../../core/brand/provide-brand';
import { AppointmentReceipt, AvailabilityResponse, BOOKING_TODAY } from '../booking-api';

/**
 * /book confirmation: details → OTP → confirm → receipt, through the real page and router with mocked HTTP.
 * "Booked" may appear only from the server's receipt; retries must reuse the Idempotency-Key.
 */
describe('booking confirmation', () => {
  const TODAY = '2030-01-05';
  const SUNDAY = '2030-01-06';
  const PHONE = '+15550100001';
  const TOKEN = 'T'.repeat(43);

  let harness: RouterTestingHarness;
  const http = () => TestBed.inject(HttpTestingController);
  const root = () => harness.routeNativeElement as HTMLElement;
  const summary = () => root().querySelector('.summary') as HTMLElement;
  const text = () => summary().textContent ?? '';

  async function settle(): Promise<void> {
    TestBed.tick();
    await new Promise((resolve) => setTimeout(resolve));
    TestBed.tick();
  }

  function availability(starts: string[]): AvailabilityResponse {
    return {
      doctorId: 'd-a',
      serviceId: 's-1',
      date: SUNDAY,
      timeZone: 'Africa/Cairo',
      bookingWindow: { firstDate: TODAY, lastDate: '2030-01-19' },
      slots: starts.map((t) => ({
        startAtUtc: `${SUNDAY}T${t}:00Z`,
        endAtUtc: `${SUNDAY}T${t}:30Z`,
        startLocal: `${SUNDAY}T${t}:00+02:00`,
        endLocal: `${SUNDAY}T${t}:30+02:00`,
      })),
    };
  }

  const receipt: AppointmentReceipt = {
    reference: 'DC-7KQ2M-X9D4P',
    status: 'confirmed',
    doctorId: 'd-a',
    serviceId: 's-1',
    startAtUtc: `${SUNDAY}T08:00:00Z`,
    endAtUtc: `${SUNDAY}T08:30:00Z`,
    startLocal: `${SUNDAY}T10:00:00+02:00`,
    appointmentEndLocal: `${SUNDAY}T10:30:00+02:00`,
    durationMinutes: 30,
    timeZone: 'Africa/Cairo',
  };

  /** Opens /book with online booking enabled, picks the only service, Sunday and the 08:00Z slot. */
  async function openWithSlot(onlineBooking = true): Promise<void> {
    await harness.navigateByUrl('/book');
    await settle();
    http().expectOne('/api/services').flush({ items: [{ id: 's-1', name: 'Checkup', durationMinutes: 30, doctorIds: ['d-a'] }] });
    http().expectOne('/api/doctors').flush({ items: [{ id: 'd-a', name: 'Doctor A' }] });
    http().expectOne('/api/booking/capabilities').flush({ onlineBooking });
    await settle();
    click('input[name="service"][value="s-1"]');
    await settle();
    http().expectOne((r) => r.url === '/api/availability').flush(availability([]));
    await settle();
    click(`input[name="date"][value="${SUNDAY}"]`);
    await settle();
    http().expectOne((r) => r.url === '/api/availability').flush(availability(['08', '09'].map((h) => `${h}:00`)));
    await settle();
    click(`input[name="slot"][value="${SUNDAY}T08:00:00Z"]`);
    await settle();
  }

  function click(selector: string): void {
    const element = root().querySelector<HTMLElement>(selector);
    expect(element, selector).not.toBeNull();
    element!.click();
  }

  function type(selector: string, value: string): void {
    const input = summary().querySelector<HTMLInputElement>(selector)!;
    input.value = value;
    input.dispatchEvent(new Event('input'));
  }

  async function submit(): Promise<void> {
    summary().querySelector<HTMLButtonElement>('button[type="submit"]')!.click();
    await settle();
  }

  async function verifyPhone(): Promise<void> {
    type('#patient-name', 'Amal Test');
    type('#patient-phone', '+1 555 010-0001');
    await submit();
    const send = http().expectOne('/api/otp/send');
    expect(send.request.body).toEqual({ phone: PHONE }); // normalized
    send.flush({ challengeId: 'c-1', expiresAtUtc: '2030-01-05T10:05:00Z', resendAfterSeconds: 60, codeLength: 6 }, { status: 202, statusText: 'Accepted' });
    await settle();
    type('#otp-code', '123456');
    await submit();
    const verify = http().expectOne('/api/otp/verify');
    expect(verify.request.body).toEqual({ challengeId: 'c-1', code: '123456', fullName: 'Amal Test' });
    verify.flush({ verificationToken: TOKEN, expiresAtUtc: '2030-01-05T10:15:00Z' });
    await settle();
  }

  function confirmButton(): HTMLButtonElement {
    return [...summary().querySelectorAll<HTMLButtonElement>('button')].find((b) => /تأكيد الحجز|إعادة المحاولة|جارٍ/.test(b.textContent ?? ''))!;
  }

  function bookingRequest(): TestRequest {
    return http().expectOne((r) => r.url === '/api/appointments');
  }

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [
        provideRouter(routes),
        provideBrand(),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: BOOKING_TODAY, useValue: () => TODAY },
      ],
    });
    harness = await RouterTestingHarness.create();
    localStorage.clear();
    sessionStorage.clear();
  });

  afterEach(() => {
    http().match(() => true);
  });

  it('asks for no patient data when online booking is disabled on the server', async () => {
    await openWithSlot(false);

    expect(text()).toContain('تأكيد الحجز الإلكتروني غير متاح حاليًا');
    expect(summary().querySelectorAll('input').length).toBe(0);
    expect(summary().querySelector('a[href="tel:+201016033698"]')?.textContent).toContain('01016033698');
  });

  it('verifies the phone, books with an Idempotency-Key and shows only the server receipt', async () => {
    await openWithSlot();
    expect(text()).not.toContain('تم تأكيد حجزك');
    expect(summary().querySelector('a[href^="tel:"]')).toBeNull(); // no fallback while online booking works

    await verifyPhone();
    expect(text()).not.toContain('تم تأكيد حجزك'); // OTP success is not a booking

    confirmButton().click();
    await settle();
    confirmButton().click(); // double click while pending
    await settle();

    const request = bookingRequest(); // exactly one request despite two clicks
    expect(request.request.method).toBe('POST');
    expect(request.request.headers.get('Idempotency-Key')).toMatch(/^[A-Za-z0-9_-]{16,100}$/);
    expect(request.request.body).toEqual({ doctorId: 'd-a', serviceId: 's-1', startAtUtc: `${SUNDAY}T08:00:00Z`, verificationToken: TOKEN });
    expect(JSON.stringify(request.request.body)).not.toContain('Amal'); // no PII in the booking request
    expect(text()).not.toContain('تم تأكيد حجزك');

    request.flush(receipt, { status: 201, statusText: 'Created' });
    await settle();

    expect(text()).toContain('تم تأكيد حجزك');
    expect(summary().querySelector('.receipt__reference')?.textContent?.trim()).toBe('DC-7KQ2M-X9D4P');
    expect(summary().querySelector('.receipt__reference')?.classList).toContain('dc-ltr');
    expect([...root().querySelectorAll<HTMLInputElement>('input[name="slot"]')].every((i) => i.matches(':disabled'))).toBe(true);
    expect(JSON.stringify({ ...localStorage }) + JSON.stringify({ ...sessionStorage })).not.toContain(TOKEN);
  });

  it('retries a failed confirmation with the same Idempotency-Key', async () => {
    await openWithSlot();
    await verifyPhone();

    confirmButton().click();
    await settle();
    const first = bookingRequest();
    const key = first.request.headers.get('Idempotency-Key');
    first.error(new ProgressEvent('error'));
    await settle();

    expect(text()).toContain('لن يُكرَّر الحجز');
    expect(text()).not.toContain('تم تأكيد حجزك');
    expect(summary().querySelector('a[href="tel:+201016033698"]')).not.toBeNull(); // help by phone next to an error
    confirmButton().click();
    await settle();

    const retry = bookingRequest();
    expect(retry.request.headers.get('Idempotency-Key')).toBe(key);
    retry.flush(receipt, { status: 200, statusText: 'OK' }); // replay of the committed booking
    await settle();
    expect(text()).toContain('DC-7KQ2M-X9D4P');
  });

  it('when the slot was taken, refreshes availability and books another time with a new key', async () => {
    await openWithSlot();
    await verifyPhone();
    confirmButton().click();
    await settle();
    const first = bookingRequest();
    const firstKey = first.request.headers.get('Idempotency-Key');
    first.flush({ status: 409, code: 'booking.slot_unavailable' }, { status: 409, statusText: 'Conflict' });
    await settle();

    expect(text()).toContain('لم يعد هذا الوقت متاحًا');
    http().expectOne((r) => r.url === '/api/availability').flush(availability(['09:00']));
    await settle();
    expect(root().querySelector(`input[name="slot"][value="${SUNDAY}T08:00:00Z"]`)).toBeNull();

    click(`input[name="slot"][value="${SUNDAY}T09:00:00Z"]`);
    await settle();
    confirmButton().click();
    await settle();

    const second = bookingRequest();
    expect(second.request.headers.get('Idempotency-Key')).not.toBe(firstKey);
    expect(second.request.body.verificationToken).toBe(TOKEN); // proof was not spent by the failed attempt
    expect(second.request.body.startAtUtc).toBe(`${SUNDAY}T09:00:00Z`);
  });

  it('returns to phone verification when the proof expired or was already used', async () => {
    await openWithSlot();
    await verifyPhone();
    confirmButton().click();
    await settle();
    bookingRequest().flush({ status: 401, code: 'booking.verification_required' }, { status: 401, statusText: 'Unauthorized' });
    await settle();

    expect(text()).toContain('تحقّق من رقمك مرة أخرى');
    expect(summary().querySelector('#patient-phone')).not.toBeNull();
  });

  it('explains incorrect and expired codes', async () => {
    await openWithSlot();
    type('#patient-name', 'Amal Test');
    type('#patient-phone', PHONE);
    await submit();
    http().expectOne('/api/otp/send').flush({ challengeId: 'c-1', expiresAtUtc: 'x', resendAfterSeconds: 60, codeLength: 6 }, { status: 202, statusText: 'Accepted' });
    await settle();

    type('#otp-code', '12');
    await submit();
    expect(text()).toContain('6 أرقام');
    expect(http().match('/api/otp/verify')).toEqual([]);

    type('#otp-code', '000000');
    await submit();
    http().expectOne('/api/otp/verify').flush({ status: 400, code: 'otp.code_incorrect', attemptsRemaining: 2 }, { status: 400, statusText: 'Bad Request' });
    await settle();
    expect(text()).toContain('المحاولات المتبقية: 2');

    await submit();
    http().expectOne('/api/otp/verify').flush({ status: 422, code: 'otp.challenge_unavailable' }, { status: 422, statusText: 'Unprocessable' });
    await settle();
    expect(text()).toContain('اطلب رمزًا جديدًا');
  });

  it('validates name and phone locally and explains server throttling', async () => {
    await openWithSlot();

    type('#patient-name', 'A');
    type('#patient-phone', '0100 123');
    await submit();
    expect(text()).toContain('اكتب الاسم');
    expect(text()).toContain('بالصيغة الدولية');
    expect(http().match('/api/otp/send')).toEqual([]);

    type('#patient-name', 'Amal Test');
    type('#patient-phone', PHONE);
    await submit();
    http().expectOne('/api/otp/send').flush({ status: 429, code: 'otp.resend_too_soon', retryAfterSeconds: 45 }, { status: 429, statusText: 'Too Many' });
    await settle();
    expect(text()).toContain('أُرسل رمز قبل قليل');
    expect(summary().querySelector<HTMLButtonElement>('button[type="submit"]')!.disabled).toBe(true); // cooldown
  });
});
