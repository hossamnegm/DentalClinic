import { provideHttpClient, withFetch, withInterceptors } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../../../app.routes';
import { provideBrand } from '../../../core/brand/provide-brand';
import { TEST_SESSION, navigateAs, nextRequest, settle } from '../../../testing/admin-testing';
import { headingOutlineProblem } from '../../../testing/page-checks';
import { adminHttpInterceptor } from '../auth/admin-auth';
import { AppointmentReport, dayNumber, rangeProblem } from './admin-reports-api';

/** MVP-015 /admin/reports against mocked HTTP: the server decides "today", the latest selection wins, nothing is stored. */
describe('admin reports page', () => {
  let harness: RouterTestingHarness;
  const http = () => TestBed.inject(HttpTestingController);
  const root = () => harness.fixture.nativeElement as HTMLElement;
  const text = () => root().textContent ?? '';
  const query = <T extends Element = HTMLElement>(selector: string) => root().querySelector<T>(selector);
  const values = () => [...root().querySelectorAll('.kpi__value')].map((v) => v.textContent?.trim());
  const isReport = (r: TestRequest) => r.request.url === '/api/admin/reports/appointments';
  const nextReport = () => nextRequest(isReport, 'GET /api/admin/reports/appointments');

  const report = (overrides: Partial<AppointmentReport> = {}): AppointmentReport => ({
    from: '2030-01-05',
    to: '2030-01-05',
    timeZone: 'Africa/Cairo',
    total: 12,
    confirmed: 3,
    checkedIn: 1,
    inProgress: 1,
    completed: 4,
    cancelled: 2,
    noShow: 1,
    ...overrides,
  });

  function setDates(from: string, to: string): void {
    for (const [id, value] of [['#report-from', from], ['#report-to', to]] as const) {
      const input = query<HTMLInputElement>(id)!;
      input.value = value;
      input.dispatchEvent(new Event('input'));
    }
  }

  async function apply(): Promise<void> {
    query<HTMLFormElement>('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    await settle();
  }

  beforeEach(async () => {
    localStorage.clear();
    sessionStorage.clear();
    TestBed.configureTestingModule({
      providers: [
        provideRouter(routes, withComponentInputBinding()),
        provideBrand(),
        provideHttpClient(withFetch(), withInterceptors([adminHttpInterceptor])),
        provideHttpClientTesting(),
      ],
    });
    harness = await RouterTestingHarness.create();
    await navigateAs(harness, '/admin/reports', TEST_SESSION);
  });

  afterEach(() => {
    expect(localStorage.length).toBe(0);
    expect(sessionStorage.length).toBe(0);
  });

  it('first asks the server for its clinic-local today, then shows the four exact KPIs, the other statuses and the explanation', async () => {
    const first = await nextReport();
    expect(first.request.params.keys()).toEqual([]); // no browser-computed dates
    first.flush(report());
    await settle();

    expect(query('dc-admin-reports-page h1')?.textContent).toContain('التقارير');
    expect(query<HTMLInputElement>('#report-from')!.value).toBe('2030-01-05');
    expect(query<HTMLInputElement>('#report-to')!.value).toBe('2030-01-05');
    expect(values()).toEqual(['12', '4', '2', '1']);
    expect([...root().querySelectorAll('.kpi__label')].map((l) => l.textContent?.trim())).toEqual(['إجمالي المواعيد', 'المكتملة', 'الملغاة', 'عدم الحضور']);
    expect([...root().querySelectorAll('.breakdown__list dd')].map((d) => d.textContent?.trim())).toEqual(['3', '1', '1']);
    expect(text()).toContain('Africa/Cairo');
    expect(text()).toContain('حسب تاريخه المحدد حاليًا (وليس تاريخ إنشائه)');
    expect(query('label[for="report-from"]')?.textContent).toContain('من تاريخ');
    expect(query('label[for="report-to"]')?.textContent).toContain('إلى تاريخ');
    expect(query('nav#admin-nav a[aria-current="page"]')?.getAttribute('href')).toBe('/admin/reports');
    expect(headingOutlineProblem(root())).toBeNull();
  });

  it('applies a chosen inclusive range and shows an empty period as zeros', async () => {
    (await nextReport()).flush(report());
    await settle();
    setDates('2030-01-01', '2030-01-31');
    await apply();
    const request = await nextReport();

    expect(request.request.params.get('from')).toBe('2030-01-01');
    expect(request.request.params.get('to')).toBe('2030-01-31');
    request.flush(report({ from: '2030-01-01', to: '2030-01-31', total: 0, confirmed: 0, checkedIn: 0, inProgress: 0, completed: 0, cancelled: 0, noShow: 0 }));
    await settle();
    expect(values()).toEqual(['0', '0', '0', '0']);
    expect(text()).toContain('لا توجد مواعيد في هذه الفترة');
    expect(query('.result__period')?.textContent).toContain('من ');
  });

  it('refuses an empty, reversed or over-long range before asking the server', async () => {
    (await nextReport()).flush(report());
    await settle();

    for (const [from, to, message] of [
      ['', '2030-01-05', 'اختر تاريخي البداية والنهاية'],
      ['2030-01-06', '2030-01-05', 'تاريخ النهاية يجب أن يكون'],
      ['2030-01-01', '2031-01-02', '366 يومًا كحد أقصى'],
    ] as const) {
      setDates(from, to);
      await apply();
      expect(query('.filter__problem')?.textContent).toContain(message);
      expect(http().match(() => true).filter((r) => isReport({ request: r.request } as TestRequest))).toEqual([]);
    }
    expect(rangeProblem('2030-01-01', '2031-01-01')).toBeNull(); // 366 days is allowed
    expect(dayNumber('2030-02-30')).toBeNull();
  });

  it('shows the error states, offers a retry only where it can help and retries the same range', async () => {
    (await nextReport()).flush({ code: 'admin.clinic_timezone_not_configured' }, { status: 503, statusText: 'Service Unavailable' });
    await settle();
    expect(query('[role="alert"]')?.textContent).toContain('لم يُضبط توقيت العيادة');
    expect([...root().querySelectorAll('button')].some((b) => b.textContent?.includes('إعادة المحاولة'))).toBe(false);
    expect(values()).toEqual([]); // never a false zero

    setDates('2030-02-01', '2030-02-02');
    await apply();
    (await nextReport()).flush({ code: 'admin.forbidden' }, { status: 403, statusText: 'Forbidden' });
    await settle();
    expect(text()).toContain('ليست لديك صلاحية');

    await apply();
    (await nextReport()).error(new ProgressEvent('error'), { status: 0, statusText: 'Unknown Error' });
    await settle();
    expect(text()).toContain('تعذّر الاتصال بالخادم');
    [...root().querySelectorAll<HTMLButtonElement>('button')].find((b) => b.textContent?.includes('إعادة المحاولة'))!.click();
    const retry = await nextReport();
    expect(retry.request.params.get('from')).toBe('2030-02-01');
    expect(retry.request.params.get('to')).toBe('2030-02-02');
    retry.flush({ code: 'admin.invalid_report_query' }, { status: 400, statusText: 'Bad Request' });
    await settle();
    expect(text()).toContain('تعذّر إعداد التقرير بهذه التواريخ');
  });

  it('an older answer that arrives after a newer selection never replaces it', async () => {
    (await nextReport()).flush(report());
    await settle();
    setDates('2030-03-01', '2030-03-01');
    await apply();
    const older = await nextReport();
    setDates('2030-04-01', '2030-04-02');
    await apply();
    const newer = await nextReport();

    newer.flush(report({ from: '2030-04-01', to: '2030-04-02', total: 7, completed: 7, confirmed: 0, checkedIn: 0, inProgress: 0, cancelled: 0, noShow: 0 }));
    await settle();
    older.flush(report({ from: '2030-03-01', to: '2030-03-01', total: 99 }));
    await settle();

    expect(values()[0]).toBe('7');
    expect(query<HTMLInputElement>('#report-from')!.value).toBe('2030-04-01');
    expect(query<HTMLInputElement>('#report-to')!.value).toBe('2030-04-02');
  });
});
