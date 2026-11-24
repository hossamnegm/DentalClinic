import { provideHttpClient, withFetch, withInterceptors } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../../../app.routes';
import { provideBrand } from '../../../core/brand/provide-brand';
import { FABRICATED_FACT_PATTERN, headingOutlineProblem } from '../../../testing/page-checks';
import { TEST_SESSION, appointment, navigateAs, nextRequest, page, settle } from '../../../testing/admin-testing';
import { adminHttpInterceptor } from '../auth/admin-auth';
import { matchesSearch } from './admin-appointments-api';

/** /admin/appointments: week calendar, day list, filters, pagination and every loading/empty/error state. */
describe('admin appointments page', () => {
  let harness: RouterTestingHarness;
  const http = () => TestBed.inject(HttpTestingController);
  const root = () => harness.fixture.nativeElement as HTMLElement;
  const text = () => root().textContent ?? '';
  const query = <T extends Element = HTMLElement>(selector: string) => root().querySelector<T>(selector);
  const all = <T extends Element = HTMLElement>(selector: string) => [...root().querySelectorAll<T>(selector)];
  const list = () => nextRequest((r) => r.request.url === '/api/admin/appointments', 'GET /api/admin/appointments');
  const buttonByText = (label: string) => all<HTMLButtonElement>('button').find((b) => b.textContent?.includes(label))!;

  const SUNDAY = appointment({ id: 'a1', startLocal: '2030-01-06T10:00:00+02:00', reference: 'DC-AAAAA-11111' });
  const SUNDAY_LATER = appointment({
    id: 'a2',
    startLocal: '2030-01-06T11:00:00+02:00',
    reference: 'DC-AAAAA-22222',
    patient: { id: 'p-2', fullName: 'Second Patient', phoneE164: '+15550100002' },
    doctor: { id: 'd-2', name: 'Dr. Beta' },
  });
  const TODAY = appointment({ id: 'a0', startLocal: '2030-01-05T13:00:00+02:00', reference: 'DC-AAAAA-00000' });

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
    for (const doctors of http().match('/api/doctors')) {
      doctors.flush({ items: [{ id: 'd-1', name: 'Dr. Alpha' }, { id: 'd-2', name: 'Dr. Beta' }] });
    }
  });

  async function answer(request: TestRequest, body: object | null, error?: { status: number; statusText: string }) {
    if (error) request.flush(body, error);
    else request.flush(body);
    await settle();
  }

  it('first asks for the server default range (clinic today … +6) and renders a 7-day calendar', async () => {
    const first = await list();
    expect(first.request.params.has('from')).toBe(false);
    expect(first.request.params.has('to')).toBe(false);
    expect(first.request.params.get('limit')).toBe('50');
    expect(query('[aria-busy="true"] .dc-skeleton')).not.toBeNull();

    await answer(first, page([TODAY, SUNDAY, SUNDAY_LATER]));

    const days = all('ol.week > li');
    expect(days.length).toBe(7);
    expect(days[0].classList).toContain('is-today');
    expect(days[0].querySelectorAll('dc-appointment-item').length).toBe(1);
    expect(days[1].querySelectorAll('dc-appointment-item').length).toBe(2);
    expect(days[2].textContent).toContain('لا مواعيد');
    expect(text()).toContain('Africa/Cairo');
    expect(days[1].textContent).toContain('10:00');
    expect(days[1].querySelector('a[href^="tel:"]')).toBeNull(); // compact cells: time, patient, service only
    expect(headingOutlineProblem(root())).toBeNull();
    expect(text()).not.toMatch(FABRICATED_FACT_PATTERN);

    // A day header opens that day's full list, with phones (LTR) and references.
    days[1].querySelector<HTMLButtonElement>('button.day__open')!.click();
    const day = await list();
    expect(day.request.params.get('from')).toBe('2030-01-06');
    expect(day.request.params.get('to')).toBe('2030-01-06');
    await answer(day, page([SUNDAY, SUNDAY_LATER], { from: '2030-01-06', to: '2030-01-06' }));
    expect(all('ul.list dc-appointment-item').length).toBe(2);
    expect(query('ul.list a[href="tel:+15550100001"] bdi[dir="ltr"]')?.textContent).toBe('+15550100001');
    expect(text()).toContain('DC-AAAAA-11111');
  });

  it('groups by the server calendar date: a cross-midnight snapshot lands in exactly one column, with calendar times', async () => {
    // Booked in Cairo at Sun 23:00 (+02:00); the clinic calendar is now Riyadh, where that is Mon 00:00 (+03:00).
    const crossMidnight = appointment({
      id: 'x1',
      reference: 'DC-XXXXX-00001',
      startLocal: '2030-01-06T23:00:00+02:00',
      appointmentEndLocal: '2030-01-06T23:30:00+02:00',
      startAtUtc: '2030-01-06T21:00:00Z',
      timeZone: 'Africa/Cairo',
      calendarDate: '2030-01-07',
      calendarStartLocal: '2030-01-07T00:00:00+03:00',
      calendarEndLocal: '2030-01-07T00:30:00+03:00',
    });
    await answer(await list(), page([TODAY, crossMidnight], { timeZone: 'Asia/Riyadh' }));

    const days = all('ol.week > li');
    const columnsWith = (ref: string) => days.filter((d) => d.textContent?.includes(ref) || d.querySelector(`[aria-label*="${ref}"]`));
    const monday = days[2]; // Sat 5, Sun 6, Mon 7
    expect(monday.querySelectorAll('dc-appointment-item').length).toBe(1);
    expect(days[1].querySelectorAll('dc-appointment-item').length).toBe(0); // no phantom on the snapshot's date
    expect(monday.textContent).toContain('00:00');
    expect(monday.textContent).not.toContain('23:00');
    const total = days.reduce((n, d) => n + d.querySelectorAll('dc-appointment-item').length, 0);
    expect(total).toBe(2); // every returned item is shown exactly once
    expect(columnsWith('DC-XXXXX-00001').length).toBeLessThanOrEqual(1);
    expect(text()).toContain('Asia/Riyadh');
  });

  it('moves week by week and switches to a single-day list with explicit clinic dates', async () => {
    await answer(await list(), page([TODAY]));

    buttonByText('الأسبوع التالي').click();
    const nextWeek = await list();
    expect(nextWeek.request.params.get('from')).toBe('2030-01-12');
    expect(nextWeek.request.params.get('to')).toBe('2030-01-18');
    await answer(nextWeek, page([], { from: '2030-01-12', to: '2030-01-18' }));
    expect(text()).toContain('لا توجد مواعيد في هذه الفترة');

    buttonByText('يوم').click();
    const day = await list();
    expect(day.request.params.get('from')).toBe('2030-01-12');
    expect(day.request.params.get('to')).toBe('2030-01-12');
    await answer(day, page([], { from: '2030-01-12', to: '2030-01-12' }));

    // "اليوم" returns to the clinic's today, learned from the server's first default answer (never the browser clock).
    all<HTMLButtonElement>('button').find((b) => b.textContent?.trim() === 'اليوم')!.click();
    const today = await list();
    expect(today.request.params.get('from')).toBe('2030-01-05');
    expect(today.request.params.get('to')).toBe('2030-01-05');
    await answer(today, page([TODAY], { from: '2030-01-05', to: '2030-01-05' }));
    expect(all('ul.list dc-appointment-item').length).toBe(1);
  });

  it('filters by doctor on the server and looks up a full reference on the server', async () => {
    await answer(await list(), page([SUNDAY, SUNDAY_LATER]));

    const select = query<HTMLSelectElement>('#appointments-doctor')!;
    select.value = 'd-2';
    select.dispatchEvent(new Event('change'));
    const byDoctor = await list();
    expect(byDoctor.request.params.get('doctorId')).toBe('d-2');
    await answer(byDoctor, page([SUNDAY_LATER]));

    const search = query<HTMLInputElement>('#appointments-search')!;
    search.value = 'dc-aaaaa-22222';
    search.dispatchEvent(new Event('input'));
    const byReference = await list();
    expect(byReference.request.params.get('reference')).toBe('DC-AAAAA-22222');
    await answer(byReference, page([SUNDAY_LATER]));
    expect(all('dc-appointment-item').length).toBe(1);
  });

  it('searches loaded appointments by name or phone digits without another request', async () => {
    await answer(await list(), page([SUNDAY, SUNDAY_LATER]));

    const search = query<HTMLInputElement>('#appointments-search')!;
    search.value = 'second';
    search.dispatchEvent(new Event('input'));
    await settle();
    expect(all('dc-appointment-item').length).toBe(1);
    expect(http().match((r) => r.url === '/api/admin/appointments')).toEqual([]);

    search.value = 'zzz-nothing';
    search.dispatchEvent(new Event('input'));
    await settle();
    expect(text()).toContain('لا توجد نتائج مطابقة');

    expect(matchesSearch(SUNDAY_LATER, '0100 002')).toBe(true);
    expect(matchesSearch(SUNDAY_LATER, 'Dr. Beta')).toBe(true);
    expect(matchesSearch(SUNDAY, 'Second')).toBe(false);
  });

  it('loads more with the server cursor and appends in order', async () => {
    await answer(await list(), page([SUNDAY], { nextCursor: 'CURSOR-1' }));
    expect(text()).toContain('تحميل المزيد');

    buttonByText('تحميل المزيد').click();
    const more = await list();
    expect(more.request.params.get('cursor')).toBe('CURSOR-1');
    await answer(more, page([SUNDAY_LATER]));

    expect(all('dc-appointment-item').length).toBe(2);
    expect(text()).not.toContain('تحميل المزيد');
  });

  it('shows a retryable error and recovers', async () => {
    (await list()).error(new ProgressEvent('error'));
    await settle();

    expect(query('[role="alert"]')?.textContent).toContain('تعذّر الاتصال بالخادم');
    buttonByText('إعادة المحاولة').click();
    await answer(await list(), page([SUNDAY]));
    expect(all('dc-appointment-item').length).toBe(1);
  });

  it('explains a missing clinic time zone without a pointless retry', async () => {
    await answer(await list(), { code: 'admin.clinic_timezone_not_configured' }, { status: 503, statusText: 'Service Unavailable' });

    expect(query('[role="alert"]')?.textContent).toContain('لم يُضبط توقيت العيادة');
    expect(all('button').some((b) => b.textContent?.includes('إعادة المحاولة'))).toBe(false);
  });
});
