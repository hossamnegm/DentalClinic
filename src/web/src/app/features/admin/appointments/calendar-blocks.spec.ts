import { provideHttpClient, withFetch, withInterceptors } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../../../app.routes';
import { provideBrand } from '../../../core/brand/provide-brand';
import { FABRICATED_FACT_PATTERN } from '../../../testing/page-checks';
import { TEST_SESSION, appointment, navigateAs, nextRequest, page, settle } from '../../../testing/admin-testing';
import { adminHttpInterceptor } from '../auth/admin-auth';
import { CalendarBlock, CalendarBlockPage, blockTouches, lastBlockDate } from './calendar-blocks-api';

function block(overrides: Partial<CalendarBlock> & { calendarStartLocal: string; calendarEndLocal: string }): CalendarBlock {
  return {
    id: 'b-1',
    doctor: { id: 'd-1', name: 'Dr. Alpha' },
    status: 'active',
    startAtUtc: '2030-01-06T08:00:00Z',
    endAtUtc: '2030-01-06T09:00:00Z',
    timeZone: 'Africa/Cairo',
    calendarDate: overrides.calendarStartLocal.slice(0, 10),
    reason: 'Fictional staff training',
    createdByStaffId: 'staff-1',
    createdAtUtc: '2030-01-05T09:00:00Z',
    releasedAtUtc: null,
    releasedByStaffId: null,
    version: 1,
    canRelease: true,
    ...overrides,
  };
}

const blockPage = (items: CalendarBlock[], overrides: Partial<CalendarBlockPage> = {}): CalendarBlockPage => ({
  from: '2030-01-05',
  to: '2030-01-11',
  timeZone: 'Africa/Cairo',
  items,
  truncated: false,
  ...overrides,
});

const MORNING = block({ id: 'b-1', calendarStartLocal: '2030-01-06T10:00:00+02:00', calendarEndLocal: '2030-01-06T11:00:00+02:00' });
const NIGHT = block({
  id: 'b-2',
  calendarStartLocal: '2030-01-07T23:00:00+02:00',
  calendarEndLocal: '2030-01-08T01:00:00+02:00',
  reason: 'Fictional maintenance',
});

describe('manual calendar blocks', () => {
  it('projects half-open blocks onto every clinic-local day they touch', () => {
    expect(blockTouches(NIGHT, '2030-01-07')).toBe(true);
    expect(blockTouches(NIGHT, '2030-01-08')).toBe(true);
    expect(blockTouches(NIGHT, '2030-01-09')).toBe(false);
    const untilMidnight = block({ calendarStartLocal: '2030-01-06T22:00:00+02:00', calendarEndLocal: '2030-01-07T00:00:00+02:00' });
    expect(lastBlockDate(untilMidnight)).toBe('2030-01-06'); // an end at 00:00 does not occupy the next day
    expect(blockTouches(untilMidnight, '2030-01-07')).toBe(false);
  });

  describe('on /admin/appointments', () => {
    let harness: RouterTestingHarness;
    const http = () => TestBed.inject(HttpTestingController);
    const root = () => harness.fixture.nativeElement as HTMLElement;
    const text = () => root().textContent ?? '';
    const all = <T extends Element = HTMLElement>(selector: string) => [...root().querySelectorAll<T>(selector)];
    const button = (label: string) => all<HTMLButtonElement>('button').find((b) => b.textContent?.trim().startsWith(label))!;
    const appointments = () => nextRequest((r) => r.request.url === '/api/admin/appointments', 'GET /api/admin/appointments');
    const blocks = () =>
      nextRequest((r) => r.request.url === '/api/admin/calendar/blocks' && r.request.method === 'GET', 'GET /api/admin/calendar/blocks');

    async function flush(request: TestRequest, body: object | null, error?: { status: number; statusText: string }) {
      if (error) request.flush(body, error);
      else request.flush(body);
      await settle();
    }

    /** Both requests of one calendar load, answered blocks first (the page shows nothing until both settle). */
    async function loadWith(items: CalendarBlock[], overrides: Partial<CalendarBlockPage> = {}) {
      const b = await blocks();
      const a = await appointments();
      b.flush(blockPage(items, overrides));
      await flush(a, page([appointment({ id: 'a1', startLocal: '2030-01-06T12:00:00+02:00', reference: 'DC-AAAAA-11111' })]));
      return { a, b };
    }

    function fill(selector: string, value: string, event: 'input' | 'change' = 'input') {
      const el = root().querySelector<HTMLInputElement | HTMLSelectElement>(selector)!;
      el.value = value;
      el.dispatchEvent(new Event(event));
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
      await navigateAs(harness, '/admin/appointments', TEST_SESSION);
      for (const doctors of http().match('/api/doctors')) {
        doctors.flush({ items: [{ id: 'd-1', name: 'Dr. Alpha' }] });
      }
    });

    it('shows persisted blocks next to appointments, a cross-midnight block in both day columns, with the stored times', async () => {
      const { b } = await loadWith([MORNING, NIGHT]);
      expect(b.request.params.has('from')).toBe(false); // same server default range as the appointments

      const days = all('ol.week > li');
      expect(days[1].querySelectorAll('dc-calendar-block-item').length).toBe(1);
      expect(days[1].querySelectorAll('dc-appointment-item').length).toBe(1);
      expect(days[1].textContent).toContain('10:00–11:00');
      expect(days[1].textContent).toContain('Fictional staff training');
      expect(days[2].querySelectorAll('dc-calendar-block-item').length).toBe(1);
      expect(days[3].querySelectorAll('dc-calendar-block-item').length).toBe(1); // 23:00 → 01:00 next day
      expect(days[3].textContent).toContain('23:00');
      expect(days[3].textContent).toContain('01:00');
      expect(days[4].querySelectorAll('dc-calendar-block-item').length).toBe(0);
      expect(text()).not.toMatch(FABRICATED_FACT_PATTERN);
    });

    it('creates a block with one Idempotency-Key per attempt, shows conflicts, then the persisted interval and reloads', async () => {
      await loadWith([]);
      button('حجب وقت').click();
      await settle();
      fill('#block-doctor', 'd-1', 'change');
      fill('#block-start-date', '2030-01-06', 'change');
      fill('#block-start-time', '10:00');
      fill('#block-end-time', '11:00');
      fill('#block-reason', '  Fictional staff training  ');
      button('حجب الوقت').click();
      await settle();

      const first = await nextRequest((r) => r.request.method === 'POST' && r.request.url === '/api/admin/calendar/blocks', 'POST block');
      expect(first.request.body).toEqual({ doctorId: 'd-1', start: '2030-01-06T10:00', end: '2030-01-06T11:00', reason: 'Fictional staff training' });
      const key = first.request.headers.get('Idempotency-Key');
      expect(key).toBeTruthy();
      expect(button('جارٍ الحفظ').disabled).toBe(true); // no duplicate submit while in flight
      await flush(first, null, { status: 0, statusText: 'Unknown Error' }); // network failure: same attempt

      button('حجب الوقت').click();
      await settle();
      const retry = await nextRequest((r) => r.request.method === 'POST' && r.request.url === '/api/admin/calendar/blocks', 'POST retry');
      expect(retry.request.headers.get('Idempotency-Key')).toBe(key);
      await flush(retry, { code: 'booking.slot_unavailable' }, { status: 409, statusText: 'Conflict' });
      expect(root().querySelector('[role=alert]')?.textContent).toContain('تتداخل مع موعد محجوز');
      expect(root().querySelector('[role=status].dc-notice')).toBeNull(); // no fake success

      fill('#block-end-time', '10:30');
      button('حجب الوقت').click();
      await settle();
      const third = await nextRequest((r) => r.request.method === 'POST' && r.request.url === '/api/admin/calendar/blocks', 'POST new attempt');
      expect(third.request.headers.get('Idempotency-Key')).not.toBe(key); // the server answered: a changed form is a new attempt
      third.flush(block({ calendarStartLocal: '2030-01-06T10:00:00+02:00', calendarEndLocal: '2030-01-06T10:30:00+02:00' }));
      await settle();

      expect(root().querySelector('[role=status].dc-notice')?.textContent).toContain('10:00–10:30');
      expect(root().querySelector('#block-doctor')).toBeNull(); // form closed
      await loadWith([MORNING]); // both appointments and blocks reloaded from the server
      expect(all('dc-calendar-block-item').length).toBe(1);
    });

    it('a same-key retry that replays an already-released block warns instead of claiming the time is blocked', async () => {
      await loadWith([]);
      button('حجب وقت').click();
      await settle();
      fill('#block-doctor', 'd-1', 'change');
      fill('#block-start-date', '2030-01-06', 'change');
      fill('#block-start-time', '10:00');
      fill('#block-end-time', '11:00');
      fill('#block-reason', 'Fictional staff training');
      button('حجب الوقت').click();
      await settle();
      const lost = await nextRequest((r) => r.request.method === 'POST' && r.request.url === '/api/admin/calendar/blocks', 'POST block');
      const key = lost.request.headers.get('Idempotency-Key');
      await flush(lost, null, { status: 0, statusText: 'Unknown Error' }); // committed on the server, response lost

      // Meanwhile another staff member released it; the retry replays the block's CURRENT state.
      button('حجب الوقت').click();
      await settle();
      const retry = await nextRequest((r) => r.request.method === 'POST' && r.request.url === '/api/admin/calendar/blocks', 'POST retry');
      expect(retry.request.headers.get('Idempotency-Key')).toBe(key);
      retry.flush({ ...MORNING, status: 'released', version: 2, canRelease: false, releasedAtUtc: '2030-01-05T11:00:00Z', releasedByStaffId: 'staff-2' }, {
        headers: { 'Idempotent-Replayed': 'true' },
      });
      await settle();

      const notice = root().querySelector('[role=status].dc-notice')?.textContent ?? '';
      expect(notice).not.toContain('تم حجب الوقت');
      expect(notice).toContain('حُرِّر');
      expect(notice).toContain('غير محجوب الآن');
      await loadWith([]); // current calendar data reloaded: the released block is not shown as occupying time
      expect(all('dc-calendar-block-item').length).toBe(0);
    });

    it('releases only after confirmation with the loaded version and reloads; a stale version reloads too', async () => {
      await loadWith([MORNING]);
      button('تحرير الوقت').click();
      await settle();
      expect(http().match((r) => r.method === 'POST').length).toBe(0); // nothing sent before confirming
      button('تأكيد التحرير').click();
      await settle();

      const release = await nextRequest((r) => r.request.url === '/api/admin/calendar/blocks/b-1/release', 'POST release');
      expect(release.request.body).toEqual({ expectedVersion: 1 });
      await flush(release, { code: 'booking.block_version_mismatch' }, { status: 412, statusText: 'Precondition Failed' });
      expect(text()).toContain('تغيّر هذا الوقت المحجوب');
      await loadWith([{ ...MORNING, version: 1 }]);

      button('تحرير الوقت').click();
      await settle();
      button('تأكيد التحرير').click();
      await settle();
      const again = await nextRequest((r) => r.request.url === '/api/admin/calendar/blocks/b-1/release', 'POST release 2');
      await flush(again, { ...MORNING, status: 'released', version: 2, canRelease: false });
      expect(root().querySelector('[role=status].dc-notice')?.textContent).toContain('تم تحرير الوقت');
      await loadWith([]);
      expect(all('dc-calendar-block-item').length).toBe(0);
    });

    it('never lets an older range overwrite a newer one, and a blocks failure keeps appointments with a warning', async () => {
      const oldBlocks = await blocks();
      const oldAppointments = await appointments();
      button('الأسبوع التالي').click(); // disabled until loaded
      await settle();
      oldBlocks.flush(blockPage([MORNING]));
      await flush(oldAppointments, page([]));

      button('الأسبوع التالي').click();
      await settle();
      const newBlocks = await blocks();
      const newAppointments = await appointments();
      fill('#appointments-doctor', 'd-1', 'change'); // a third load (doctor filter) supersedes the second
      await settle();
      const latestBlocks = await blocks();
      const latestAppointments = await appointments();
      expect(latestBlocks.request.params.get('doctorId')).toBe('d-1');
      newBlocks.flush(blockPage([NIGHT]));
      await flush(newAppointments, page([]));
      latestBlocks.flush({ code: 'x' }, { status: 500, statusText: 'Server Error' });
      await flush(latestAppointments, page([appointment({ id: 'a9', startLocal: '2030-01-06T12:00:00+02:00', reference: 'DC-AAAAA-99999' })]));

      expect(text()).not.toContain('Fictional maintenance'); // the superseded response was ignored
      expect(all('dc-appointment-item').length).toBe(1);
      expect(text()).toContain('تعذّر تحميل الأوقات المحجوبة');
    });
  });
});
