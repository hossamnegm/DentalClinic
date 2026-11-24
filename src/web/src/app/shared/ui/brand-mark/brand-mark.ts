import { ChangeDetectionStrategy, Component, inject, input } from '@angular/core';
import { BRAND } from '../../../core/brand/brand.config';

/**
 * TEMPORARY logo mark: an original, abstract tooth on a rounded tile. It is a replaceable placeholder and
 * not a real clinic logo. Colours come from the --dc-brand-mark-* tokens in src/styles/_tokens.scss.
 * To replace the logo, swap the SVG below (keep the viewBox square) and update public/favicon.svg.
 */
@Component({
  selector: 'dc-brand-mark',
  template: `
    <svg
      viewBox="0 0 48 48"
      [attr.width]="size()"
      [attr.height]="size()"
      focusable="false"
      [attr.role]="decorative() ? null : 'img'"
      [attr.aria-hidden]="decorative() ? 'true' : null"
      [attr.aria-label]="decorative() ? null : brand.name"
    >
      <rect width="48" height="48" rx="14" class="tile" />
      <path
        class="glyph"
        d="M17.5 11C13.6 11 11 14 11 18.2c0 4.6 2.5 7.1 3.3 11.2c.7 3.7 1.6 7.6 3.9 7.6c2.6 0 2.9-5.3 4.1-7.7c.7-1.3 2.7-1.3 3.4 0c1.2 2.4 1.5 7.7 4.1 7.7c2.3 0 3.2-3.9 3.9-7.6c.8-4.1 3.3-6.6 3.3-11.2C37 14 34.4 11 30.5 11c-2.7 0-4 1.4-6.5 1.4S20.2 11 17.5 11Z"
      />
      <path class="shine" d="M16 19.5c.4-2.6 2-4.2 4.6-4.4" />
      <circle class="accent" cx="36.5" cy="11.5" r="2.5" />
    </svg>
  `,
  styles: `
    :host {
      display: inline-flex;
      flex: none;
      line-height: 0;
    }
    .tile {
      fill: var(--dc-brand-mark-tile);
    }
    .glyph {
      fill: var(--dc-brand-mark-glyph);
    }
    .shine {
      fill: none;
      stroke: var(--dc-brand-mark-tile);
      stroke-width: 2.2;
      stroke-linecap: round;
    }
    .accent {
      fill: var(--dc-brand-mark-accent);
    }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BrandMark {
  protected readonly brand = inject(BRAND);

  readonly size = input(40);
  /** True when the clinic name is shown next to the mark, so the mark adds nothing for screen readers. */
  readonly decorative = input(true);
}
