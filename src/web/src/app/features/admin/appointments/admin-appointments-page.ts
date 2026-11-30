import { HttpClient, httpResource } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal, viewChild } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { EmptyState } from '../../../shared/ui/empty-state/empty-state';
import { Icon } from '../../../shared/ui/icon/icon';
import { SectionHeading } from '../../../shared/ui/section-heading/section-heading';
import {
  ItemsResponse,
  PublicDoctor,
  addDays,
  dateRange,
  formatDayMonth,
  formatLongDate,
  formatWeekday,
} from '../../public/booking/booking-api';
import { AdminAuth } from '../auth/admin-auth';
import {
  ADMIN_APPOINTMENTS_URL,
  ADMIN_LOAD_ERROR_TEXT,
  AdminAppointment,
  AdminAppointmentPage,
  AdminLoadError,
  PAGE_SIZE,
  REFERENCE_PATTERN,
  adminLoadError,
  appointmentParams,
  groupByLocalDate,
  matchesSearch,
} from './admin-appointments-api';
import { AppointmentDetailDialog } from './appointment-detail-dialog';
import { CALENDAR_BLOCKS_URL, CalendarBlock, CalendarBlockPage, blockTimeLabel, blockTouches } from './calendar-blocks-api';
import { CalendarBlockForm, CalendarBlockItem } from './calendar-blocks';
import { AppointmentItem } from './appointment-item';
import { StaffBookingForm } from './staff-booking';
import { StaffBookingReceipt } from './staff-booking-api';

type View = 'week' | 'day';

interface DayColumn {
  readonly date: string;
  readonly weekday: string;
  readonly dayMonth: string;
  readonly isToday: boolean;
  readonly items: readonly AdminAppointment[];
  readonly blocks: readonly CalendarBlock[];
}

/**
 * /admin/appointments: real appointments from the server, read-only. Week calendar (7 columns on wide screens, a
 * day-by-day agenda on phones) or a single-day list; doctor filter and reference lookup on the server, free-text
 * search over the loaded results; keyset "load more". All dates and times are clinic-local as sent by the server.
 * Nothing is cached or stored in the browser; the data lives only in this component.
 */
@Component({
  selector: 'dc-admin-appointments-page',
  imports: [EmptyState, Icon, SectionHeading, AppointmentItem, AppointmentDetailDialog, CalendarBlockForm, CalendarBlockItem, StaffBookingForm],
  templateUrl: './admin-appointments-page.html',
  styleUrl: './admin-appointments-page.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminAppointmentsPage {
  private readonly http = inject(HttpClient);
  private readonly auth = inject(AdminAuth);
  private requestId = 0;
  private readonly details = viewChild.required(AppointmentDetailDialog);

  protected readonly view = signal<View>('week');
  /** First clinic-local day shown; null = the server's default (clinic "today"). */
  protected readonly anchor = signal<string | null>(null);
  protected readonly doctorId = signal('');
  protected readonly search = signal('');

  protected readonly loading = signal(true);
  protected readonly loadingMore = signal(false);
  protected readonly error = signal<AdminLoadError | null>(null);
  protected readonly page = signal<AdminAppointmentPage | null>(null);
  protected readonly items = signal<readonly AdminAppointment[]>([]);
  /** Clinic "today", learned from the server's default range (the browser time zone is never trusted). */
  protected readonly clinicToday = signal<string | null>(null);
  protected readonly status = signal('');
  /** Persisted manual blocks overlapping the loaded range (MVP-008); reloaded with the appointments. */
  protected readonly blocks = signal<readonly CalendarBlock[]>([]);
  protected readonly blocksFailed = signal(false);
  protected readonly blocksTruncated = signal(false);
  protected readonly showBlockForm = signal(false);
  protected readonly blockNotice = signal('');
  /** MVP-010 staff booking form (the receipt stays inside it until closed). */
  protected readonly showStaffBooking = signal(false);

  protected readonly doctorsResource = httpResource<ItemsResponse<PublicDoctor>>(() => '/api/doctors');
  protected readonly doctors = computed(() => (this.doctorsResource.hasValue() ? this.doctorsResource.value().items : []));
  /** EDHR-002A: controls only for what the server would accept (it re-checks every request). */
  protected readonly canBook = computed(() => this.auth.can('appointments.manage'));
  /** Doctors the account may block time for: all (clinic admin), only the own linked doctor, or none. */
  protected readonly blockDoctors = computed(() => {
    const session = this.auth.session();
    if (!this.auth.can('calendar.blocks.manage')) return [];
    if (session?.calendarBlockScope === 'all') return this.doctors();
    return session?.calendarBlockScope === 'own' ? this.doctors().filter((d) => d.id === session.linkedDoctorId) : [];
  });
  protected readonly canBlock = computed(
    () => this.auth.can('calendar.blocks.manage') && (this.auth.session()?.calendarBlockScope === 'all' || this.blockDoctors().length > 0),
  );
  protected readonly initialBlockDoctorId = computed(() =>
    this.auth.session()?.calendarBlockScope === 'own' ? (this.blockDoctors()[0]?.id ?? '') : this.doctorId(),
  );

  protected readonly errorText = computed(() => (this.error() ? ADMIN_LOAD_ERROR_TEXT[this.error()!] : ''));
  protected readonly referenceSearch = computed(() => {
    const term = this.search().trim().toUpperCase();
    return REFERENCE_PATTERN.test(term) ? term : null;
  });
  protected readonly visible = computed(() =>
    this.referenceSearch() ? this.items() : this.items().filter((item) => matchesSearch(item, this.search())),
  );
  protected readonly rangeLabel = computed(() => {
    const page = this.page();
    if (!page) return '';
    return page.from === page.to ? formatLongDate(page.from) : `${formatLongDate(page.from)} – ${formatLongDate(page.to)}`;
  });
  /** Blocks are hidden only while a booking reference is searched (they have none). */
  protected readonly shownBlocks = computed(() => (this.referenceSearch() ? [] : this.blocks()));
  protected readonly dayBlocks = computed(() => {
    const day = this.page()?.from;
    return day ? this.shownBlocks().filter((b) => blockTouches(b, day)) : [];
  });
  protected readonly columns = computed<DayColumn[]>(() => {
    const page = this.page();
    if (!page) return [];
    const groups = groupByLocalDate(this.visible());
    return dateRange(page.from, page.to).map((date) => ({
      date,
      weekday: formatWeekday(date),
      dayMonth: formatDayMonth(date),
      isToday: date === this.clinicToday(),
      items: groups.get(date) ?? [],
      blocks: this.shownBlocks().filter((b) => blockTouches(b, date)),
    }));
  });
  protected readonly nothingToShow = computed(() =>
    this.visible().length === 0 && (this.view() === 'week' ? this.shownBlocks().length === 0 : this.dayBlocks().length === 0),
  );

  constructor() {
    void this.load();
    // Private data is dropped as soon as the page goes away (logout, navigation).
    inject(DestroyRef).onDestroy(() => {
      this.requestId++;
      this.items.set([]);
      this.blocks.set([]);
      this.page.set(null);
    });
  }

  protected setView(view: View): void {
    if (this.view() === view) return;
    this.view.set(view);
    this.anchor.set(this.anchor() ?? this.page()?.from ?? null);
    void this.load();
  }

  protected move(direction: -1 | 1): void {
    const start = this.anchor() ?? this.page()?.from;
    if (!start) return;
    this.anchor.set(addDays(start, direction * (this.view() === 'week' ? 7 : 1)));
    void this.load();
  }

  protected goToToday(): void {
    this.anchor.set(this.view() === 'day' ? this.clinicToday() : null);
    void this.load();
  }

  /** From a week column: that day's full list (phones, references). */
  protected openDay(date: string): void {
    this.view.set('day');
    this.anchor.set(date);
    void this.load();
  }

  protected pickDate(value: string): void {
    if (!/^\d{4}-\d{2}-\d{2}$/.test(value)) return;
    this.anchor.set(value);
    void this.load();
  }

  protected selectDoctor(value: string): void {
    this.doctorId.set(value);
    void this.load();
  }

  protected onSearch(value: string): void {
    const wasReference = this.referenceSearch();
    this.search.set(value);
    if (this.referenceSearch() !== wasReference) void this.load();
  }

  /** Opens the server-backed detail (history + allowed actions) for one appointment. */
  protected openDetails(item: AdminAppointment): void {
    this.details().open(item.reference);
  }

  /** After a committed staff change: reload the current view from the server (no optimistic edits). */
  protected refresh(): void {
    void this.load();
  }

  protected openStaffBooking(): void {
    this.blockNotice.set('');
    this.showStaffBooking.set(true);
  }

  /**
   * A booking the server committed (or replayed): show the calendar day that holds it, reloaded from the server, so it
   * appears exactly as persisted. The receipt itself is shown by the form. Filters that could hide it are reset first:
   * the doctor filter follows the booking's doctor (cleared if that doctor is not in the list) and any free-text or
   * reference search is cleared.
   */
  protected staffBooked(receipt: StaffBookingReceipt): void {
    this.doctorId.set(this.doctors().some((d) => d.id === receipt.doctor.id) ? receipt.doctor.id : '');
    this.search.set('');
    this.view.set('day');
    this.anchor.set(receipt.calendarDate);
    void this.load();
  }

  protected openBlockForm(): void {
    this.blockNotice.set('');
    this.showBlockForm.set(true);
  }

  /**
   * The server's persisted block is announced by its CURRENT status, then appointments and blocks are reloaded. A
   * same-key retry (lost response) can return a block someone released meanwhile: never claim the time is blocked then.
   */
  protected blockCreated(block: CalendarBlock): void {
    this.showBlockForm.set(false);
    const interval = `${blockTimeLabel(block, formatDayMonth)} بتوقيت العيادة`;
    this.blockNotice.set(
      block.status === 'active'
        ? `تم حجب الوقت لـ ${block.doctor.name ?? 'الطبيب'}: ${interval}.`
        : `هذا الطلب أنشأ سابقًا وقتًا محجوبًا (${interval}) لكنه حُرِّر بعد ذلك، لذلك هذا الوقت غير محجوب الآن. أنشئ حجبًا جديدًا إن كنت ما زلت تحتاجه.`,
    );
    void this.load();
  }

  protected blockChanged(message: string): void {
    this.blockNotice.set(message);
    void this.load();
  }

  protected retry(): void {
    void this.load();
  }

  protected async loadMore(): Promise<void> {
    const cursor = this.page()?.nextCursor;
    if (!cursor || this.loadingMore()) return;
    this.loadingMore.set(true);
    const id = this.requestId;
    try {
      const next = await firstValueFrom(this.http.get<AdminAppointmentPage>(ADMIN_APPOINTMENTS_URL, { params: this.params(cursor) }));
      if (id !== this.requestId) return;
      this.items.update((items) => [...items, ...next.items]);
      this.page.set(next);
      this.status.set(`تم تحميل ${this.items().length} موعدًا.`);
    } catch (error) {
      if (id === this.requestId) this.error.set(adminLoadError(error));
    } finally {
      if (id === this.requestId) this.loadingMore.set(false);
    }
  }

  private range(): { from?: string; to?: string } {
    const anchor = this.anchor();
    return anchor ? { from: anchor, to: this.view() === 'week' ? addDays(anchor, 6) : anchor } : {};
  }

  private params(cursor?: string) {
    const { from, to } = this.range();
    return appointmentParams({
      from,
      to,
      doctorId: this.doctorId() || undefined,
      reference: this.referenceSearch() ?? undefined,
      limit: PAGE_SIZE,
      cursor,
    });
  }

  private async load(): Promise<void> {
    const id = ++this.requestId;
    this.loading.set(true);
    this.loadingMore.set(false);
    this.error.set(null);
    this.status.set('جارٍ تحميل المواعيد…');
    // Blocks load in parallel for the same range and doctor; a blocks failure never hides the appointments.
    const blocks = firstValueFrom(
      this.http.get<CalendarBlockPage>(CALENDAR_BLOCKS_URL, { params: appointmentParams({ ...this.range(), doctorId: this.doctorId() || undefined }) }),
    ).then(
      (result) => result,
      () => null,
    );
    try {
      const page = await firstValueFrom(this.http.get<AdminAppointmentPage>(ADMIN_APPOINTMENTS_URL, { params: this.params() }));
      const blockPage = await blocks;
      if (id !== this.requestId) return;
      this.blocks.set(blockPage?.items ?? []);
      this.blocksFailed.set(blockPage === null);
      this.blocksTruncated.set(blockPage?.truncated ?? false);
      if (this.anchor() === null) this.clinicToday.set(page.from);
      if (this.view() === 'day' && this.anchor() === null) this.anchor.set(page.from);
      this.page.set(page);
      this.items.set(page.items);
      this.status.set(page.items.length === 0 ? 'لا توجد مواعيد في هذه الفترة.' : `تم تحميل ${page.items.length} موعدًا.`);
    } catch (error) {
      if (id !== this.requestId) return;
      this.page.set(null);
      this.items.set([]);
      this.blocks.set([]);
      this.error.set(adminLoadError(error));
      this.status.set('تعذّر تحميل المواعيد.');
    } finally {
      if (id === this.requestId) this.loading.set(false);
    }
  }
}
