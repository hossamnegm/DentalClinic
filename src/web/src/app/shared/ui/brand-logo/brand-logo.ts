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
      grid-template-columns: auto minmax(0, auto);
      justify-content: start;
      justify-self: start;
      align-items: center;
      column-gap: var(--dc-space-3);
      min-inline-size: 0;
      max-inline-size: 100%;
      color: var(--dc-color-heading);
    }
    :host(.is-inverse) {
      color: var(--dc-color-text-inverse);
    }
    dc-brand-mark {
      grid-row: span 2;
    }
    /* The clinic name may wrap on narrow screens instead of widening the page. */
    .name {
      font-size: clamp(var(--dc-text-base), 0.9rem + 0.5vw, var(--dc-text-lg));
      font-weight: var(--dc-weight-bold);
      line-height: 1.35;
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
    /* With a caption (the admin top bar) a phone has no room for the full name: the caption stays visible and the
       name remains for screen readers. */
    :host(.has-caption) .name {
      position: absolute;
      inline-size: 1px;
      block-size: 1px;
      overflow: hidden;
      clip-path: inset(50%);
    }
    :host(.has-caption) .caption {
      grid-row: span 2;
    }
    @media (min-width: 30rem) {
      :host(.has-caption) .name {
        position: static;
        inline-size: auto;
        block-size: auto;
        overflow: visible;
        clip-path: none;
      }
      :host(.has-caption) .caption {
        grid-row: auto;
      }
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
