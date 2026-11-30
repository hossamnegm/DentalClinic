import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { BRAND, telUri } from '../../../core/brand/brand.config';
import { Icon } from '../icon/icon';

/**
 * "Call the clinic" on the booking and inquiries number: the way to reach the clinic whenever something cannot be done
 * online. A secondary button by default; `look` switches to a button for dark surfaces or to a text link.
 */
@Component({
  selector: 'dc-call-link',
  imports: [Icon],
  template: `
    <a [class]="classes()" [href]="href">
      <dc-icon name="phone" [size]="20" />
      <span>{{ label() }}</span>
      <span class="dc-ltr">{{ phone.number }}</span>
    </a>
  `,
  styles: `
    :host {
      display: inline-flex;
    }
    :host(.is-block) {
      display: flex;
      flex-direction: column;
    }
    .dc-btn {
      flex-wrap: wrap;
    }
    .text-link {
      display: inline-flex;
      flex-wrap: wrap;
      align-items: center;
      gap: var(--dc-space-2);
      min-block-size: var(--dc-tap-target);
    }
  `,
  host: { '[class.is-block]': 'block()' },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class CallLink {
  protected readonly phone = inject(BRAND).phones.booking;
  protected readonly href = telUri(this.phone.e164);

  readonly label = input('اتصل للحجز');
  readonly look = input<'button' | 'inverse' | 'link'>('button');
  readonly large = input(false);
  readonly block = input(false);

  protected readonly classes = computed(() => {
    if (this.look() === 'link') return 'dc-link text-link';
    const variant = this.look() === 'inverse' ? 'dc-btn--inverse' : 'dc-btn--secondary';
    return ['dc-btn', variant, this.large() ? 'dc-btn--lg' : '', this.block() ? 'dc-btn--block' : ''].join(' ').trim();
  });
}
