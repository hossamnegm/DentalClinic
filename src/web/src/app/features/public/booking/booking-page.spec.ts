import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../../../app.routes';
import { provideBrand } from '../../../core/brand/provide-brand';
import { AvailabilityResponse, BOOKING_TODAY, PublicDoctor, PublicService } from './booking-api';

/**
 * /book selection flow against mocked HTTP: real component, real router, real httpResource.
 * The page must only READ public APIs and must never collect patient data or pretend to confirm a booking.
 */
describe('booking page', () => {
  const TODAY = '2030-01-05';
  const DOCTOR_A: PublicDoctor = { id: 'd-a', name: 'Doctor A' };
  const DOCTOR_B: PublicDoctor = { id: 'd-b', name: 'Doctor B' };
  const CHECKUP: PublicService = { id: 's-1', name: 'Checkup', durationMinutes: 30, doctorIds: ['d-a'] };
  const CLEANING: PublicService = { id: 's-2', name: 'Cleaning', durationMinutes: 45, doctorIds: ['d-a', 'd-b'] };
  const WINDOW = { firstDate: TODAY, lastDate: '2030-01-19' };

  let harness: RouterTestingHarness;
  const http = () => TestBed.inject(HttpTestingController);
  const root = () => harness.routeNativeElement as HTMLElement;
  const text = () => root().textContent ?? '';
  const all = <T extends Element>(selector: string) => [...root().querySelectorAll<T>(selector)];

  async function settle(): Promise<void> {
    TestBed.tick();
    await new Promise((resolve) => setTimeout(resolve));
    TestBed.tick();
  }

  async function open(services: PublicService[] = [CHECKUP, CLEANING], doctors: PublicDoctor[] = [DOCTOR_A, DOCTOR_B]) {
    await harness.navigateByUrl('/book');
    await settle();
    http().expectOne('/api/services').flush({ items: services });
    http().expectOne('/api/doctors').flush({ items: doctors });
    // Online booking disabled on the server: the summary must not ask for patient data.
    for (const request of http().match('/api/booking/capabilities')) request.flush({ onlineBooking: false });
    await settle();
  }

  function availabilityRequest(): TestRequest {
    return http().expectOne((r) => r.url === '/api/availability');
  }

  function response(date: string, startTimes: string[]): AvailabilityResponse {
    return {
      doctorId: 'd-a',
      serviceId: 's-1',
      date,
      timeZone: 'Africa/Cairo',
      bookingWindow: WINDOW,
      slots: startTimes.map((t) => ({
        startAtUtc: `${date}T${t}:00Z`,
        endAtUtc: `${date}T${t}:30Z`,
        startLocal: `${date}T${t}:00+02:00`,
        endLocal: `${date}T${t}:30+02:00`,
      })),
    };
  }

  async function choose(name: string, value: string): Promise<void> {
    const input = root().querySelector<HTMLInputElement>(`input[name="${name}"][value="${value}"]`);
    expect(input, `${name}=${value} should be selectable`).not.toBeNull();
    input!.click();
    await settle();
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
  });

  afterEach(() => {
    // Never a write request, whatever the test did.
    expect(http().match((r) => r.method !== 'GET')).toEqual([]);
    http().match(() => true); // drop any still-pending GETs
  });

  it('lists the catalog services with Latin-digit durations and has no patient-data fields or form', async () => {
    await open();

    expect(all('input[name="service"]').map((i) => (i as HTMLInputElement).value)).toEqual(['s-1', 's-2']);
    expect(text()).toContain('30 دقيقة');
    expect(text()).toContain('45 دقيقة');
    expect(root().querySelector('form')).toBeNull();
    expect(all('input:not([type="radio"]), textarea, select')).toEqual([]);
  });

  it('auto-selects the only eligible doctor and requests availability for today', async () => {
    await open();
    await choose('service', 's-1');

    expect((root().querySelector('input[name="doctor"][value="d-a"]') as HTMLInputElement).checked).toBe(true);
    const request = availabilityRequest();
    expect(request.request.method).toBe('GET');
    expect(request.request.params.get('serviceId')).toBe('s-1');
    expect(request.request.params.get('doctorId')).toBe('d-a');
    expect(request.request.params.get('date')).toBe(TODAY);
  });

  it('waits for a doctor choice when several doctors offer the service', async () => {
    await open();
    await choose('service', 's-2');

    expect(all('input[name="doctor"]').length).toBe(2);
    expect(http().match((r) => r.url === '/api/availability')).toEqual([]);

    await choose('doctor', 'd-b');
    expect(availabilityRequest().request.params.get('doctorId')).toBe('d-b');
  });

  it('shows slots grouped by time of day; with online booking disabled on the server, confirmation stays disabled', async () => {
    await open();
    await choose('service', 's-1');
    availabilityRequest().flush(response(TODAY, ['09:00', '10:30', '17:00']));
    await settle();

    expect(all('input[name="slot"]').map((i) => (i as HTMLInputElement).value)).toEqual([
      `${TODAY}T09:00:00Z`,
      `${TODAY}T10:30:00Z`,
      `${TODAY}T17:00:00Z`,
    ]);
    expect(all('.slots__group').map((g) => g.getAttribute('aria-label'))).toEqual(['صباحًا', 'بعد الظهر والمساء']);
    expect(text()).toContain('Africa/Cairo');

    await choose('slot', `${TODAY}T17:00:00Z`);

    const summary = root().querySelector('.summary')!;
    expect(summary.textContent).toContain('Checkup');
    expect(summary.textContent).toContain('Doctor A');
    expect(summary.querySelector('.dc-ltr')?.textContent?.trim()).toBe('17:00');
    expect(summary.textContent).toContain('تأكيد الحجز الإلكتروني غير متاح حاليًا');
    expect(summary.textContent).toContain('لم يُحجز أي موعد');
    const confirm = summary.querySelector<HTMLButtonElement>('button')!;
    expect(confirm.disabled).toBe(true);
    expect(summary.querySelector('a[href="tel:+201016033698"]')).not.toBeNull(); // the phone stays available
  });

  it('cancels the in-flight availability request when the date changes', async () => {
    await open();
    await choose('service', 's-1');
    const first = availabilityRequest();

    await choose('date', '2030-01-06');

    expect(first.cancelled).toBe(true);
    expect(availabilityRequest().request.params.get('date')).toBe('2030-01-06');
  });

  it('moves to the clinic-local first date when the browser date is behind the clinic (422 date_in_past)', async () => {
    await open();
    await choose('service', 's-1');
    availabilityRequest().flush(
      { status: 422, code: 'booking.date_in_past', bookingWindow: { firstDate: '2030-01-06', lastDate: '2030-01-20' } },
      { status: 422, statusText: 'Unprocessable Entity' },
    );
    await settle();

    expect(availabilityRequest().request.params.get('date')).toBe('2030-01-06');
    expect((all<HTMLInputElement>('input[name="date"]')[0]).value).toBe('2030-01-06');
  });

  it('pages through the booking window seven days at a time', async () => {
    await open();
    await choose('service', 's-1');
    availabilityRequest().flush(response(TODAY, ['09:00']));
    await settle();

    expect(all<HTMLInputElement>('input[name="date"]').map((i) => i.value)).toEqual([
      '2030-01-05', '2030-01-06', '2030-01-07', '2030-01-08', '2030-01-09', '2030-01-10', '2030-01-11',
    ]);

    all<HTMLButtonElement>('.days-nav button')[1].click();
    await settle();

    expect(all<HTMLInputElement>('input[name="date"]')[0].value).toBe('2030-01-12');
    expect(http().match((r) => r.url === '/api/availability')).toEqual([]); // paging alone does not refetch
  });

  it('offers the next day when a day has no free times', async () => {
    await open();
    await choose('service', 's-1');
    availabilityRequest().flush(response(TODAY, []));
    await settle();

    expect(text()).toContain('لا توجد مواعيد متاحة في هذا اليوم');
    root().querySelector<HTMLButtonElement>('dc-empty-state button')!.click();
    await settle();

    expect(availabilityRequest().request.params.get('date')).toBe('2030-01-06');
  });

  it('explains honestly when availability is not configured on the server (503)', async () => {
    await open();
    await choose('service', 's-1');
    availabilityRequest().flush(
      { status: 503, code: 'booking.availability_not_configured' },
      { status: 503, statusText: 'Service Unavailable' },
    );
    await settle();

    expect(text()).toContain('عرض المواعيد غير مُهيّأ بعد');
    expect(all('input[name="slot"]')).toEqual([]);
    expect(root().querySelector('dc-empty-state a[href="tel:+201016033698"]')).not.toBeNull();
  });

  it('offers to reload the catalog when the service or doctor is no longer bookable (404 doctor_not_found)', async () => {
    await open();
    await choose('service', 's-1');
    availabilityRequest().flush(
      { status: 404, code: 'booking.doctor_not_found' },
      { status: 404, statusText: 'Not Found' },
    );
    await settle();

    expect(text()).toContain('حدّث القائمة');
    root().querySelector<HTMLButtonElement>('[role="alert"] button')!.click();
    await settle();

    http().expectOne('/api/services');
    http().expectOne('/api/doctors');
  });

  it('shows a retry for network failures that requests availability again', async () => {
    await open();
    await choose('service', 's-1');
    availabilityRequest().error(new ProgressEvent('error'));
    await settle();

    const alert = root().querySelector('[role="alert"]')!;
    expect(alert.textContent).toContain('تعذّر تحميل المواعيد');
    alert.querySelector<HTMLButtonElement>('button')!.click();
    await settle();

    expect(availabilityRequest().request.params.get('date')).toBe(TODAY);
  });

  it('shows a retry when the catalog cannot be loaded', async () => {
    await harness.navigateByUrl('/book');
    await settle();
    http().expectOne('/api/services').error(new ProgressEvent('error'));
    http().expectOne('/api/doctors').flush({ items: [] });
    for (const request of http().match('/api/booking/capabilities')) request.flush({ onlineBooking: false });
    await settle();

    expect(text()).toContain('تعذّر تحميل الخدمات');
    expect(root().querySelector('[role="alert"] a[href="tel:+201016033698"]')).not.toBeNull();
    root().querySelector<HTMLButtonElement>('[role="alert"] button')!.click();
    await settle();

    http().expectOne('/api/services');
    http().expectOne('/api/doctors');
  });

  it('shows an empty state when no service is bookable', async () => {
    await open([], []);

    expect(text()).toContain('لا توجد خدمات متاحة للحجز حاليًا');
    expect(root().querySelector('dc-empty-state a[href="tel:+201016033698"]')).not.toBeNull();
    expect(http().match((r) => r.url === '/api/availability')).toEqual([]);
  });

  it('groups each step in a labelled fieldset and announces status politely', async () => {
    await open();

    expect(all('fieldset > legend').map((l) => l.textContent?.replace(/\d/g, '').trim())).toEqual(['الخدمة', 'الطبيب', 'اليوم']);
    expect(root().querySelector('[aria-live="polite"]')).not.toBeNull();
  });
});
