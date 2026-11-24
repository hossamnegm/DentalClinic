import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { EmptyState } from '../../../shared/ui/empty-state/empty-state';
import { Icon } from '../../../shared/ui/icon/icon';
import { SectionHeading } from '../../../shared/ui/section-heading/section-heading';
import { formatLongDate, localTime } from '../../public/booking/booking-api';
import {
  ADMIN_APPOINTMENTS_URL,
  ADMIN_LOAD_ERROR_TEXT,
  AdminAppointment,
  AdminAppointmentPage,
  AdminLoadError,
  adminLoadError,
  appointmentParams,
  localDate,
} from '../appointments/admin-appointments-api';
import { AppointmentItem } from '../appointments/appointment-item';
import { AdminAuth } from '../auth/admin-auth';

/** Largest page the server allows; the dashboard asks for the default range (clinic today … +6 days). */
const DASHBOARD_LIMIT = 100;

/**
 * Admin home: today's appointments and the coming week, from the real admin API (server default range, clinic time).
 * Counts are exact unless the week holds more than one page, which is said explicitly ("100+").
 */
@Component({
  selector: 'dc-admin-dashboard-page',
  imports: [EmptyState, Icon, RouterLink, SectionHeading, AppointmentItem],
  template: `
    <div class="page">
      <dc-section-heading
        [level]="1"
        eyebrow="الإدارة"
        title="لوحة الإدارة"
        [lead]="greeting()"
      />

      <p class="dc-visually-hidden" aria-live="polite">{{ status() }}</p>

      @if (loading()) {
        <div class="stats" aria-hidden="true">
          <span class="dc-skeleton stat-skeleton"></span>
          <span class="dc-skeleton stat-skeleton"></span>
          <span class="dc-skeleton stat-skeleton"></span>
        </div>
      } @else if (error()) {
        <div class="dc-notice dc-notice--warning" role="alert">
          <dc-icon name="info" [size]="20" />
          <div class="error">
            <p>{{ errorText() }}</p>
            @if (error() !== 'timezone' && error() !== 'forbidden') {
              <button type="button" class="dc-btn dc-btn--secondary" (click)="load()">إعادة المحاولة</button>
            }
          </div>
        </div>
      } @else if (page(); as current) {
        <ul class="stats" aria-label="ملخص المواعيد">
          <li class="stat dc-card">
            <span class="dc-icon-tile"><dc-icon name="calendar" /></span>
            <span class="stat__label">مواعيد اليوم</span>
            <span class="stat__value">{{ countLabel(today().length, todayIsPartial()) }}</span>
          </li>
          <li class="stat dc-card">
            <span class="dc-icon-tile"><dc-icon name="clipboard" /></span>
            <span class="stat__label">خلال 7 أيام</span>
            <span class="stat__value">{{ countLabel(activeItems().length, !!current.nextCursor) }}</span>
          </li>
          <li class="stat dc-card">
            <span class="dc-icon-tile"><dc-icon name="clock" /></span>
            <span class="stat__label">الموعد التالي</span>
            <span class="stat__value stat__value--text">{{ nextLabel() }}</span>
          </li>
        </ul>

        <section class="dc-card today" aria-labelledby="today-title">
          <div class="today__header">
            <h2 id="today-title" class="dc-card__title">مواعيد اليوم</h2>
            <p class="today__date">{{ todayLabel() }} · بتوقيت العيادة (<bdi class="dc-ltr" dir="ltr">{{ current.timeZone }}</bdi>)</p>
          </div>
          @if (today().length === 0) {
            <dc-empty-state icon="calendar" title="لا توجد مواعيد اليوم" [headingLevel]="3" [plain]="true">
              <p>لم يُحجز أي موعد لهذا اليوم حتى الآن.</p>
            </dc-empty-state>
          } @else {
            <ul class="list">
              @for (item of today(); track item.id) {
                <li><dc-appointment-item [appointment]="item" /></li>
              }
            </ul>
          }
          <a class="dc-btn dc-btn--secondary today__all" routerLink="/admin/appointments">
            عرض تقويم المواعيد
          </a>
        </section>
      }
    </div>
  `,
  styles: `
    .page {
      display: grid;
      gap: var(--dc-space-5);
    }
    .stats {
      display: grid;
      gap: var(--dc-space-3);
      list-style: none;

      @media (min-width: 40rem) {
        grid-template-columns: repeat(3, minmax(0, 1fr));
      }
    }
    .stat-skeleton {
      min-block-size: 6rem;
    }
    .stat {
      display: grid;
      grid-template-columns: auto minmax(0, 1fr);
      align-items: center;
      gap: var(--dc-space-1) var(--dc-space-3);
    }
    .stat .dc-icon-tile {
      grid-row: span 2;
    }
    .stat__label {
      color: var(--dc-color-text-muted);
      font-size: var(--dc-text-sm);
    }
    .stat__value {
      color: var(--dc-color-heading);
      font-size: var(--dc-text-h3);
      font-weight: var(--dc-weight-bold);
      font-variant-numeric: tabular-nums;
    }
    .stat__value--text {
      font-size: var(--dc-text-base);
    }
    .today {
      display: grid;
      gap: var(--dc-space-4);
    }
    .today__header {
      display: grid;
      gap: var(--dc-space-1);
    }
    .today__date {
      color: var(--dc-color-text-muted);
      font-size: var(--dc-text-sm);
    }
    .today__all {
      justify-self: start;
    }
    .list {
      display: grid;
      gap: var(--dc-space-3);
      list-style: none;
    }
    .error {
      display: grid;
      gap: var(--dc-space-3);
      justify-items: start;
    }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminDashboardPage {
  private readonly http = inject(HttpClient);
  private readonly auth = inject(AdminAuth);
  private active = true;

  protected readonly loading = signal(true);
  protected readonly error = signal<AdminLoadError | null>(null);
  protected readonly page = signal<AdminAppointmentPage | null>(null);
  protected readonly status = signal('');

  protected readonly greeting = computed(() => {
    const name = this.auth.session()?.displayName;
    return name ? `مرحبًا ${name}. هذه مواعيد اليوم والأيام السبعة القادمة.` : 'مواعيد اليوم والأيام السبعة القادمة.';
  });
  protected readonly errorText = computed(() => (this.error() ? ADMIN_LOAD_ERROR_TEXT[this.error()!] : ''));
  protected readonly today = computed<readonly AdminAppointment[]>(() => {
    const page = this.page();
    return page ? page.items.filter((item) => item.status !== 'cancelled' && localDate(item.startLocal) === page.from) : [];
  });
  /** Today is incomplete only if the page is cut off while still inside today. */
  /** Cancelled appointments stay visible in the calendar but are not counted here. */
  protected readonly activeItems = computed(() => (this.page()?.items ?? []).filter((item) => item.status !== 'cancelled'));
  protected readonly todayIsPartial = computed(() => {
    const page = this.page();
    return !!page?.nextCursor && page.items.every((item) => localDate(item.startLocal) === page.from);
  });
  protected readonly todayLabel = computed(() => (this.page() ? formatLongDate(this.page()!.from) : ''));
  protected readonly nextLabel = computed(() => {
    const now = Date.now();
    const next = this.activeItems().find((item) => Date.parse(item.startAtUtc) >= now);
    if (!next) return 'لا يوجد';
    const day = localDate(next.startLocal);
    return `${day === this.page()!.from ? 'اليوم' : formatLongDate(day)} ${localTime(next.startLocal)}`;
  });

  constructor() {
    void this.load();
    inject(DestroyRef).onDestroy(() => {
      this.active = false;
      this.page.set(null); // drop private data with the page
    });
  }

  protected countLabel(count: number, partial: boolean): string {
    return partial ? `${count}+` : String(count);
  }

  protected async load(): Promise<void> {
    this.loading.set(true);
    this.error.set(null);
    this.status.set('جارٍ تحميل المواعيد…');
    try {
      const page = await firstValueFrom(
        this.http.get<AdminAppointmentPage>(ADMIN_APPOINTMENTS_URL, { params: appointmentParams({ limit: DASHBOARD_LIMIT }) }),
      );
      if (!this.active) return;
      this.page.set(page);
      this.status.set(`مواعيد اليوم: ${this.today().length}.`);
    } catch (error) {
      if (!this.active) return;
      this.error.set(adminLoadError(error));
      this.status.set('تعذّر تحميل المواعيد.');
    } finally {
      if (this.active) this.loading.set(false);
    }
  }
}
