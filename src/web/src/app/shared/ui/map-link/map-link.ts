import { ChangeDetectionStrategy, Component, inject, input } from '@angular/core';
import { BRAND } from '../../../core/brand/brand.config';
import { Icon } from '../icon/icon';

/**
 * The approved map link. It opens in a new tab without handing the page or the referrer to the map site; nothing is
 * embedded or loaded from it before the visitor chooses to.
 */
@Component({
  selector: 'dc-map-link',
  imports: [Icon],
  template: `
    <a class="map" [href]="brand.mapUrl" target="_blank" rel="noopener noreferrer">
      <dc-icon name="map-pin" [size]="20" />
      <span>الموقع على خرائط Google</span>
      <dc-icon name="external" [size]="16" />
      <span class="dc-visually-hidden">(يفتح في نافذة جديدة)</span>
    </a>
  `,
  styles: `
    :host {
      display: inline-flex;
    }
    .map {
      display: inline-flex;
      align-items: center;
      gap: var(--dc-space-2);
      min-block-size: var(--dc-tap-target);
      border-radius: var(--dc-radius-sm);
      font-weight: var(--dc-weight-semibold);
    }
    :host(.is-inverse) .map {
      color: var(--dc-color-text-inverse);
    }
    :host(.is-inverse) .map:focus-visible {
      outline-color: var(--dc-color-focus-inverse);
    }
  `,
  host: { '[class.is-inverse]': 'inverse()' },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class MapLink {
  protected readonly brand = inject(BRAND);

  /** Use on dark (inverse) surfaces. */
  readonly inverse = input(false);
}
