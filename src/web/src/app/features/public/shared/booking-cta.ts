import { ChangeDetectionStrategy, Component, computed } from '@angular/core';
import { RouterLink } from '@angular/router';
import { CallLink } from '../../../shared/ui/call-link/call-link';
import { Icon } from '../../../shared/ui/icon/icon';
import { OnlineBooking, injectOnlineBooking } from './online-booking';

/** Plain statements only: none of them promises that a booking can or will be completed online. */
const MESSAGES: Record<OnlineBooking, string> = {
  checking: 'يمكنك الحجز أو الاستفسار بالاتصال بالعيادة.',
  available: 'تأكيد الحجز الإلكتروني متاح من صفحة الحجز.',
  unavailable: 'تأكيد الحجز الإلكتروني غير متاح حاليًا. للحجز اتصل بالعيادة.',
  unknown: 'تعذّر التحقق من توفّر تأكيد الحجز الإلكتروني. للحجز اتصل بالعيادة.',
};

/**
 * The booking call to action of the public pages: the honest current state of online confirmation, the existing booking
 * page and the booking phone. Use it at most once per page (it asks the server for the state).
 */
@Component({
  selector: 'dc-booking-cta',
  imports: [RouterLink, Icon, CallLink],
  template: `
    <p class="dc-notice status" [class.dc-notice--warning]="warning()" role="status">
      <dc-icon [name]="warning() ? 'info' : 'calendar'" [size]="20" />
      <span>{{ message() }}</span>
    </p>
    <div class="actions">
      <a class="dc-btn dc-btn--primary dc-btn--lg" routerLink="/book">
        {{ state() === 'available' ? 'احجز موعدًا إلكترونيًا' : 'صفحة الحجز' }}
        <dc-icon name="arrow-forward" [size]="20" />
      </a>
      <dc-call-link [large]="true" />
    </div>
  `,
  styles: `
    :host {
      display: grid;
      justify-items: start;
      gap: var(--dc-space-4);
    }
    .actions {
      display: flex;
      flex-wrap: wrap;
      gap: var(--dc-space-3);
    }
    /* Phones wrap the longer messages onto two lines: reserve them, so the answer does not push the page down. */
    .status {
      align-items: center;
      min-block-size: calc(2lh + var(--dc-space-5) + 2px);
    }
    @media (min-width: 48rem) {
      .status {
        min-block-size: 0;
      }
    }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BookingCta {
  protected readonly state = injectOnlineBooking();
  protected readonly message = computed(() => MESSAGES[this.state()]);
  protected readonly warning = computed(() => this.state() === 'unavailable' || this.state() === 'unknown');
}
