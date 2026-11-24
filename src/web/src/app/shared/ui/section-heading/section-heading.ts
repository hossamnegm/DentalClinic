import { ChangeDetectionStrategy, Component, input } from '@angular/core';

/** Eyebrow, heading and lead paragraph used at the top of pages and sections. */
@Component({
  selector: 'dc-section-heading',
  template: `
    @if (eyebrow()) {
      <p class="eyebrow">{{ eyebrow() }}</p>
    }
    @if (level() === 1) {
      <h1 [id]="headingId()">{{ title() }}</h1>
    } @else {
      <h2 [id]="headingId()">{{ title() }}</h2>
    }
    @if (lead()) {
      <p class="lead">{{ lead() }}</p>
    }
  `,
  styles: `
    :host {
      display: grid;
      gap: var(--dc-space-3);
      max-inline-size: 44rem;
    }
    :host(.is-centered) {
      margin-inline: auto;
      justify-items: center;
      text-align: center;
    }
    .eyebrow {
      color: var(--dc-color-primary);
      font-size: var(--dc-text-sm);
      font-weight: var(--dc-weight-bold);
    }
    h1 {
      font-size: var(--dc-text-display);
    }
    h2 {
      font-size: var(--dc-text-h2);
    }
    .lead {
      color: var(--dc-color-text-muted);
      font-size: var(--dc-text-lg);
    }
  `,
  host: { '[class.is-centered]': 'centered()' },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class SectionHeading {
  readonly title = input.required<string>();
  readonly eyebrow = input<string>();
  readonly lead = input<string>();
  readonly level = input<1 | 2>(2);
  /** Lets a <section aria-labelledby> point at the heading. */
  readonly headingId = input<string>();
  readonly centered = input(false);
}
