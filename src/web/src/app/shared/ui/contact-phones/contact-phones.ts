import { ChangeDetectionStrategy, Component, inject, input } from '@angular/core';
import { BRAND, telUri } from '../../../core/brand/brand.config';
import { Icon } from '../icon/icon';

/**
 * Both clinic numbers, each labelled with its purpose, with `tel:` links in E.164 (DEC-012). The emergency number is a
 * contact number: it is never presented as a 24-hour service.
 */
@Component({
  selector: 'dc-contact-phones',
  imports: [Icon],
  template: `
    <ul>
      @for (phone of phones; track phone.purpose) {
        <li>
          <a class="phone" [href]="phone.href">
            <dc-icon name="phone" [size]="20" />
            <span class="phone__text">
              <span class="phone__purpose">{{ phone.purpose }}</span>
              <span class="phone__number dc-ltr">{{ phone.number }}</span>
            </span>
          </a>
        </li>
      }
    </ul>
    <p class="note">لا يعني رقم الطوارئ والتواصل توفّر خدمة على مدار الساعة أو ردًا فوريًا.</p>
  `,
  styles: `
    :host {
      display: grid;
      gap: var(--dc-space-2);
    }
    ul {
      display: grid;
      gap: var(--dc-space-2);
      list-style: none;
    }
    .phone {
      display: flex;
      align-items: center;
      gap: var(--dc-space-3);
      min-block-size: var(--dc-tap-target);
      border-radius: var(--dc-radius-sm);
      color: var(--dc-color-heading);
      text-decoration: none;
    }
    .phone:hover .phone__number {
      text-decoration: underline;
    }
    .phone__text {
      display: grid;
      justify-items: start;
      line-height: 1.5;
    }
    .phone__purpose,
    .note {
      color: var(--dc-color-text-muted);
      font-size: var(--dc-text-sm);
    }
    .phone__number {
      font-size: var(--dc-text-lg);
      font-weight: var(--dc-weight-bold);
    }
    :host(.is-inverse) .phone {
      color: var(--dc-color-text-inverse);
    }
    :host(.is-inverse) .phone:focus-visible {
      outline-color: var(--dc-color-focus-inverse);
    }
    :host(.is-inverse) .phone__purpose,
    :host(.is-inverse) .note {
      color: var(--dc-color-text-inverse-muted);
    }
  `,
  host: { '[class.is-inverse]': 'inverse()' },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ContactPhones {
  private readonly brand = inject(BRAND);

  protected readonly phones = [
    { purpose: 'للحجز والاستفسار', ...this.brand.phones.booking },
    { purpose: 'للطوارئ والتواصل', ...this.brand.phones.emergency },
  ].map((phone) => ({ purpose: phone.purpose, number: phone.number, href: telUri(phone.e164) }));

  /** Use on dark (inverse) surfaces. */
  readonly inverse = input(false);
}
