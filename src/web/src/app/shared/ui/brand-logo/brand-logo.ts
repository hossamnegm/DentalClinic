import { ChangeDetectionStrategy, Component, inject, input } from '@angular/core';
import { BRAND } from '../../../core/brand/brand.config';
import { BrandMark } from '../brand-mark/brand-mark';

/** Logo lockup: mark plus clinic name, both taken from the central brand configuration. */
@Component({
  selector: 'dc-brand-logo',
  imports: [BrandMark],
  template: `
    <dc-brand-mark [size]="markSize()" />
    <span class="name">{{ brand.name }}</span>
    @if (caption()) {
      <span class="caption">{{ caption() }}</span>
    }
  `,
  styles: `
    :host {
      display: inline-grid;
      grid-template-columns: auto auto;
      justify-content: start;
      justify-self: start;
      align-items: center;
      column-gap: var(--dc-space-3);
      color: var(--dc-color-heading);
    }
    :host(.is-inverse) {
      color: var(--dc-color-text-inverse);
    }
    dc-brand-mark {
      grid-row: span 2;
    }
    .name {
      font-size: var(--dc-text-lg);
      font-weight: var(--dc-weight-bold);
      line-height: 1.3;
      white-space: nowrap;
    }
    :host(:not(.has-caption)) .name {
      grid-row: span 2;
    }
    .caption {
      color: var(--dc-color-text-muted);
      font-size: var(--dc-text-xs);
      line-height: 1.3;
    }
    :host(.is-inverse) .caption {
      color: var(--dc-color-text-inverse-muted);
    }
  `,
  host: {
    '[class.is-inverse]': 'inverse()',
    '[class.has-caption]': '!!caption()',
  },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BrandLogo {
  protected readonly brand = inject(BRAND);

  readonly markSize = input(40);
  readonly caption = input<string>();
  /** Use on dark (inverse) surfaces. */
  readonly inverse = input(false);
}
