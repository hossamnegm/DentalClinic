import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { formatMinutes, localTime } from '../../public/booking/booking-api';
import { AdminAppointment } from './admin-appointments-api';

/**
 * One appointment for staff: clinic-local time range (Latin digits), patient, phone (always LTR), service, doctor,
 * reference and status. `compact` is the narrow calendar-cell variant (time, patient, service); the day view shows all.
 */
@Component({
  selector: 'dc-appointment-item',
  template: `
    <article class="item" [class.is-compact]="compact()" [attr.aria-label]="label()">
      <p class="time">
        <!-- A time range reads left-to-right (10:00 – 10:30) even inside Arabic text. -->
        <bdi dir="ltr"
          ><time [attr.datetime]="appointment().startAtUtc">{{ start() }}</time>
          <span class="time__end"><span aria-hidden="true">&nbsp;– </span><span class="dc-visually-hidden">حتى</span>{{ end() }}</span></bdi
        >
      </p>
      <div class="body">
        <p class="patient">{{ appointment().patient.fullName ?? 'مريض غير معروف' }}</p>
        @if (compact()) {
          <p class="meta">{{ appointment().service.name ?? 'خدمة غير معروفة' }}</p>
        } @else {
          @if (appointment().patient.phoneE164; as phone) {
            <p class="phone">
              <a class="dc-link" [href]="'tel:' + phone"><bdi class="dc-ltr" dir="ltr">{{ phone }}</bdi></a>
            </p>
          }
          <p class="meta">
            <span>{{ appointment().service.name ?? 'خدمة غير معروفة' }}</span>
            <span aria-hidden="true">·</span>
            <span>{{ appointment().doctor.name ?? 'طبيب غير معروف' }}</span>
            <span aria-hidden="true">·</span>
            <span>{{ duration() }}</span>
          </p>
          <p class="footer">
            <span class="dc-badge dc-badge--neutral status">{{ statusLabel() }}</span>
            <span class="reference">رقم الحجز <bdi class="dc-ltr" dir="ltr">{{ appointment().reference }}</bdi></span>
          </p>
        }
      </div>
    </article>
  `,
  styles: `
    :host {
      display: block;
    }
    .item {
      display: grid;
      grid-template-columns: 6.5rem minmax(0, 1fr);
      gap: var(--dc-space-3);
      padding: var(--dc-space-3) var(--dc-space-4);
      border: 1px solid var(--dc-color-border);
      border-inline-start: 4px solid var(--dc-color-primary);
      border-radius: var(--dc-radius-md);
      background: var(--dc-color-surface);

      &.is-compact {
        grid-template-columns: minmax(0, 1fr);
        gap: var(--dc-space-1);
        padding: var(--dc-space-2) var(--dc-space-3);
        font-size: var(--dc-text-sm);
      }
    }
    .time {
      color: var(--dc-color-heading);
      font-weight: var(--dc-weight-bold);
      font-variant-numeric: tabular-nums;
      white-space: nowrap;
    }
    .time__end {
      color: var(--dc-color-text-muted);
      font-weight: var(--dc-weight-regular);
    }
    .is-compact .patient {
      font-size: var(--dc-text-sm);
    }
    .is-compact .meta {
      font-size: var(--dc-text-xs);
    }
    .body {
      display: grid;
      gap: var(--dc-space-1);
      min-inline-size: 0;
    }
    .patient {
      color: var(--dc-color-heading);
      font-weight: var(--dc-weight-semibold);
      overflow-wrap: anywhere;
    }
    .phone {
      font-size: var(--dc-text-sm);
    }
    .meta {
      display: flex;
      flex-wrap: wrap;
      gap: 0 var(--dc-space-2);
      color: var(--dc-color-text-muted);
      font-size: var(--dc-text-sm);
    }
    .footer {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: var(--dc-space-2) var(--dc-space-3);
      font-size: var(--dc-text-xs);
      color: var(--dc-color-text-muted);
    }
    @media (max-width: 30rem) {
      .item:not(.is-compact) {
        grid-template-columns: minmax(0, 1fr);
        gap: var(--dc-space-1);
      }
    }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AppointmentItem {
  readonly appointment = input.required<AdminAppointment>();
  readonly compact = input(false);

  protected readonly start = computed(() => localTime(this.appointment().startLocal));
  protected readonly end = computed(() => localTime(this.appointment().appointmentEndLocal));
  protected readonly duration = computed(() => formatMinutes(this.appointment().durationMinutes));
  protected readonly statusLabel = computed(() => (this.appointment().status === 'confirmed' ? 'مؤكَّد' : this.appointment().status));
  protected readonly label = computed(
    () => `${this.start()} – ${this.end()}، ${this.appointment().patient.fullName ?? 'مريض'}، ${this.appointment().service.name ?? ''}`,
  );
}
