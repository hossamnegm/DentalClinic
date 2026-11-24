import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { Icon, IconName } from '../icon/icon';

/**
 * Honest "nothing here yet" presentation: icon, heading, explanation and optional actions.
 * Body text goes in the default slot; buttons or links go in an element marked `dcEmptyStateActions`.
 */
@Component({
  selector: 'dc-empty-state',
  imports: [Icon],
  template: `
    <span class="tile"><dc-icon [name]="icon()" [size]="28" /></span>
    @if (headingLevel() === 1) {
      <h1>{{ title() }}</h1>
    } @else if (headingLevel() === 2) {
      <h2>{{ title() }}</h2>
    } @else {
      <h3>{{ title() }}</h3>
    }
    <div class="body"><ng-content /></div>
    <div class="actions"><ng-content select="[dcEmptyStateActions]" /></div>
  `,
  styles: `
    :host {
      display: grid;
      justify-items: center;
      gap: var(--dc-space-3);
      padding: var(--dc-space-6) var(--dc-space-4);
      border: 1px dashed var(--dc-color-border-control);
      border-radius: var(--dc-radius-lg);
      background: var(--dc-color-surface);
      text-align: center;
    }
    :host(.is-plain) {
      border: 0;
      background: transparent;
    }
    .tile {
      display: grid;
      place-items: center;
      inline-size: 3.5rem;
      block-size: 3.5rem;
      border-radius: 50%;
      background: var(--dc-color-surface-highlight);
      color: var(--dc-color-text-on-highlight);
    }
    h1 {
      font-size: var(--dc-text-h2);
    }
    h2,
    h3 {
      font-size: var(--dc-text-xl);
    }
    .body {
      max-inline-size: 34rem;
      color: var(--dc-color-text-muted);
    }
    .actions {
      display: flex;
      flex-wrap: wrap;
      justify-content: center;
      gap: var(--dc-space-3);
    }
    .actions:empty {
      display: none;
    }
  `,
  host: { '[class.is-plain]': 'plain()' },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class EmptyState {
  readonly title = input.required<string>();
  readonly icon = input<IconName>('info');
  readonly headingLevel = input<1 | 2 | 3>(2);
  /** Without the dashed frame, for use inside a card. */
  readonly plain = input(false);
}
