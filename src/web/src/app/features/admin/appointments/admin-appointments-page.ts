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
import { AppointmentItem } from './appointment-item';

type View = 'week' | 'day';

interface DayColumn {
  readonly date: string;
  readonly weekday: string;
  readonly dayMonth: string;
  readonly isToday: boolean;
  readonly items: readonly AdminAppointment[];
}

/**
 * /admin/appointments: real appointments from the server, read-only. Week calendar (7 columns on wide screens, a
 * day-by-day agenda on phones) or a single-day list; doctor filter and reference lookup on the server, free-text
 * search over the loaded results; keyset "load more". All dates and times are clinic-local as sent by the server.
 * Nothing is cached or stored in the browser; the data lives only in this component.
 */
@Component({
  selector: 'dc-admin-appointments-page',
  imports: [EmptyState, Icon, SectionHeading, AppointmentItem, AppointmentDetailDialog],
  templateUrl: './admin-appointments-page.html',
  styleUrl: './admin-appointments-page.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminAppointmentsPage {
  private readonly http = inject(HttpClient);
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

  protected readonly doctorsResource = httpResource<ItemsResponse<PublicDoctor>>(() => '/api/doctors');
  protected readonly doctors = computed(() => (this.doctorsResource.hasValue() ? this.doctorsResource.value().items : []));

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
    }));
  });

  constructor() {
    void this.load();
    // Private data is dropped as soon as the page goes away (logout, navigation).
    inject(DestroyRef).onDestroy(() => {
      this.requestId++;
      this.items.set([]);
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

  private params(cursor?: string) {
    const anchor = this.anchor();
    const to = anchor ? (this.view() === 'week' ? addDays(anchor, 6) : anchor) : undefined;
    return appointmentParams({
      from: anchor ?? undefined,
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
    try {
      const page = await firstValueFrom(this.http.get<AdminAppointmentPage>(ADMIN_APPOINTMENTS_URL, { params: this.params() }));
      if (id !== this.requestId) return;
      if (this.anchor() === null) this.clinicToday.set(page.from);
      if (this.view() === 'day' && this.anchor() === null) this.anchor.set(page.from);
      this.page.set(page);
      this.items.set(page.items);
      this.status.set(page.items.length === 0 ? 'لا توجد مواعيد في هذه الفترة.' : `تم تحميل ${page.items.length} موعدًا.`);
    } catch (error) {
      if (id !== this.requestId) return;
      this.page.set(null);
      this.items.set([]);
      this.error.set(adminLoadError(error));
      this.status.set('تعذّر تحميل المواعيد.');
    } finally {
      if (id === this.requestId) this.loading.set(false);
    }
  }
}
