import { httpResource } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { RouterLink } from '@angular/router';
import { CallLink } from '../../../shared/ui/call-link/call-link';
import { EmptyState } from '../../../shared/ui/empty-state/empty-state';
import { Icon } from '../../../shared/ui/icon/icon';
import { SectionHeading } from '../../../shared/ui/section-heading/section-heading';
import { BookingConfirmation } from './confirmation/booking-confirmation';
import {
  AvailabilityErrorCodes,
  AvailabilityResponse,
  AvailabilitySlot,
  BOOKING_TODAY,
  BookingWindow,
  ItemsResponse,
  PublicDoctor,
  PublicService,
  addDays,
  dateRange,
  formatDayMonth,
  formatLongDate,
  formatMinutes,
  formatWeekday,
  localTime,
  problemOf,
} from './booking-api';

const DAYS_PER_PAGE = 7;

interface SlotGroup {
  readonly label: string;
  readonly slots: readonly AvailabilitySlot[];
}

/**
 * Patient booking: service → doctor → date → available time, then phone verification and confirmation
 * (BookingConfirmation). Availability is advisory; the server revalidates everything when the booking is confirmed,
 * and "booked" is shown only from the server's committed receipt.
 */
@Component({
  selector: 'dc-booking-page',
  imports: [RouterLink, CallLink, EmptyState, Icon, SectionHeading, BookingConfirmation],
  templateUrl: './booking-page.html',
  styleUrl: './booking-page.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BookingPage {
  private readonly today = inject(BOOKING_TODAY)();

  // ---- catalog ----
  protected readonly servicesResource = httpResource<ItemsResponse<PublicService>>(() => '/api/services');
  protected readonly doctorsResource = httpResource<ItemsResponse<PublicDoctor>>(() => '/api/doctors');
  // value() throws while a resource is in error, so read it only behind hasValue().
  protected readonly services = computed(() => (this.servicesResource.hasValue() ? this.servicesResource.value().items : []));
  private readonly doctorsById = computed(
    () => new Map((this.doctorsResource.hasValue() ? this.doctorsResource.value().items : []).map((d) => [d.id, d] as const)),
  );
  protected readonly catalogLoading = computed(() => this.servicesResource.isLoading() || this.doctorsResource.isLoading());
  protected readonly catalogFailed = computed(() => !!this.servicesResource.error() || !!this.doctorsResource.error());

  // ---- selection ----
  protected readonly serviceId = signal<string | null>(null);
  protected readonly doctorId = signal<string | null>(null);
  protected readonly date = signal(this.today);
  protected readonly slotStart = signal<string | null>(null);

  protected readonly service = computed(() => this.services().find((s) => s.id === this.serviceId()) ?? null);
  protected readonly eligibleDoctors = computed(() => {
    const service = this.service();
    if (!service) return [];
    const byId = this.doctorsById();
    return service.doctorIds.map((id) => byId.get(id)).filter((d): d is PublicDoctor => !!d);
  });
  protected readonly doctor = computed(() => this.eligibleDoctors().find((d) => d.id === this.doctorId()) ?? null);

  // ---- availability (re-requested, and the previous request cancelled, whenever an input changes) ----
  protected readonly availability = httpResource<AvailabilityResponse>(() => {
    const serviceId = this.service()?.id;
    const doctorId = this.doctor()?.id;
    return serviceId && doctorId
      ? { url: '/api/availability', params: { doctorId, serviceId, date: this.date() } }
      : undefined;
  });
  protected readonly problem = computed(() => problemOf(this.availability.error()));
  protected readonly slots = computed(() => (this.availability.hasValue() ? this.availability.value().slots : []));
  protected readonly timeZone = signal<string | null>(null);
  protected readonly slot = computed(() => this.slots().find((s) => s.startAtUtc === this.slotStart()) ?? null);
  protected readonly slotGroups = computed<SlotGroup[]>(() => {
    const morning = this.slots().filter((s) => Number(localTime(s.startLocal).slice(0, 2)) < 12);
    const later = this.slots().filter((s) => Number(localTime(s.startLocal).slice(0, 2)) >= 12);
    return [
      { label: 'صباحًا', slots: morning },
      { label: 'بعد الظهر والمساء', slots: later },
    ].filter((g) => g.slots.length > 0);
  });

  // ---- date picker, driven by the server's clinic-local booking window ----
  protected readonly window = signal<BookingWindow | null>(null);
  protected readonly days = computed(() => {
    const window = this.window();
    return window ? dateRange(window.firstDate, window.lastDate) : dateRange(this.today, addDays(this.today, DAYS_PER_PAGE - 1));
  });
  protected readonly page = signal(0);
  protected readonly pageCount = computed(() => Math.max(1, Math.ceil(this.days().length / DAYS_PER_PAGE)));
  protected readonly visibleDays = computed(() =>
    this.days().slice(this.page() * DAYS_PER_PAGE, (this.page() + 1) * DAYS_PER_PAGE),
  );

  /** Announced through an aria-live region. */
  protected readonly status = computed(() => this.statusMessage());

  protected readonly format = { formatWeekday, formatDayMonth, formatLongDate, formatMinutes, localTime };
  protected readonly codes = AvailabilityErrorCodes;

  constructor() {
    // Learn the booking window and time zone from every availability answer, including 422 problems.
    effect(() => {
      const value = this.availability.hasValue() ? this.availability.value() : null;
      const problem = this.problem();
      const window = value?.bookingWindow ?? problem?.bookingWindow ?? null;
      untracked(() => {
        if (value) this.timeZone.set(value.timeZone);
        if (!window) return;
        this.window.set(window);
        // The browser's "today" can differ from the clinic's: move into the window once, never loop.
        const current = this.date();
        if (current < window.firstDate) this.selectDate(window.firstDate);
        else if (current > window.lastDate) this.selectDate(window.lastDate);
      });
    });
  }

  protected selectService(id: string): void {
    if (id === this.serviceId()) return;
    this.serviceId.set(id);
    const eligible = this.eligibleDoctors();
    const keep = eligible.some((d) => d.id === this.doctorId());
    this.doctorId.set(eligible.length === 1 ? eligible[0].id : keep ? this.doctorId() : null);
    this.slotStart.set(null);
  }

  protected selectDoctor(id: string): void {
    this.doctorId.set(id);
    this.slotStart.set(null);
  }

  protected selectDate(date: string): void {
    this.date.set(date);
    this.slotStart.set(null);
    const index = this.days().indexOf(date);
    if (index >= 0) this.page.set(Math.floor(index / DAYS_PER_PAGE));
  }

  protected selectSlot(startAtUtc: string): void {
    this.slotStart.set(startAtUtc);
  }

  protected showPage(page: number): void {
    this.page.set(Math.min(Math.max(page, 0), this.pageCount() - 1));
  }

  /** Next day inside the window, offered when a day has no free times. */
  protected readonly nextDay = computed(() => {
    const days = this.days();
    const index = days.indexOf(this.date());
    return index >= 0 && index < days.length - 1 ? days[index + 1] : null;
  });

  protected isCatalogChanged(code: string | null): boolean {
    return (
      code === AvailabilityErrorCodes.doctorNotFound ||
      code === AvailabilityErrorCodes.serviceNotFound ||
      code === AvailabilityErrorCodes.serviceNotOffered
    );
  }

  /** True once the server committed a booking: the selection is frozen so the shown details stay correct. */
  protected readonly locked = signal(false);
  /** Changing this recreates the confirmation component (fresh state, no token) for a new booking. */
  protected readonly confirmationInstance = signal(0);

  /** The chosen time was taken meanwhile: show fresh availability and let the patient choose again. */
  protected onSlotTaken(): void {
    this.slotStart.set(null);
    this.availability.reload();
  }

  protected onBooked(): void {
    this.locked.set(true);
  }

  protected startOver(): void {
    this.locked.set(false);
    this.slotStart.set(null);
    this.confirmationInstance.update((n) => n + 1);
    this.availability.reload();
  }

  protected retryCatalog(): void {
    this.servicesResource.reload();
    this.doctorsResource.reload();
  }

  protected retryAvailability(): void {
    this.availability.reload();
  }

  /** Catalog changed under the user (service/doctor no longer bookable): reload it and start over. */
  protected restartSelection(): void {
    this.serviceId.set(null);
    this.doctorId.set(null);
    this.slotStart.set(null);
    this.retryCatalog();
  }

  private statusMessage(): string {
    if (this.catalogLoading()) return 'جارٍ تحميل الخدمات.';
    if (!this.service() || !this.doctor()) return '';
    if (this.availability.isLoading()) return 'جارٍ تحميل المواعيد المتاحة.';
    if (this.problem()) return 'تعذّر عرض المواعيد.';
    const count = this.slots().length;
    const day = formatLongDate(this.date());
    return count === 0 ? `لا توجد مواعيد متاحة يوم ${day}.` : `${count} موعدًا متاحًا يوم ${day}.`;
  }
}
