import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';

/**
 * Original line icons drawn for this project (24x24 grid, stroked with currentColor).
 * Stored as path data and rendered with property bindings: no innerHTML and no sanitizer bypass.
 */
const ICONS = {
  'arrow-forward': ['M5 12h14', 'M13 6l6 6-6 6'],
  bell: ['M6 16v-5a6 6 0 1 1 12 0v5l1.5 2h-15Z', 'M10 20.5a2 2 0 0 0 4 0'],
  chart: ['M4 20h16', 'M7 16v-5', 'M12 16V6', 'M17 16v-8'],
  calendar: ['M6 5h12a2 2 0 0 1 2 2v11a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V7a2 2 0 0 1 2-2Z', 'M8 3v4M16 3v4', 'M4 10h16'],
  check: ['M5 12.5l4.5 4.5L19 7'],
  clipboard: [
    'M9 4h6v3H9Z',
    'M15 5.5h2a2 2 0 0 1 2 2V19a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V7.5a2 2 0 0 1 2-2h2',
    'M9 12h6M9 16h4',
  ],
  clock: ['M12 3a9 9 0 1 0 0 18a9 9 0 1 0 0-18Z', 'M12 7.5V12l3 2'],
  close: ['M6 6l12 12M18 6L6 18'],
  external: ['M14 4h6v6', 'M20 4l-9 9', 'M18 14v4a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h4'],
  grid: ['M4 4h7v7H4Z', 'M13 4h7v7h-7Z', 'M4 13h7v7H4Z', 'M13 13h7v7h-7Z'],
  home: ['M4 11l8-7 8 7', 'M6 9.5V20h12V9.5', 'M10 20v-5h4v5'],
  info: ['M12 3a9 9 0 1 0 0 18a9 9 0 1 0 0-18Z', 'M12 11v5', 'M12 7.75v.5'],
  lock: ['M7 11V8a5 5 0 0 1 10 0v3', 'M6 11h12a1 1 0 0 1 1 1v7a1 1 0 0 1-1 1H6a1 1 0 0 1-1-1v-7a1 1 0 0 1 1-1Z'],
  'map-pin': ['M12 21s-7-6.2-7-11.5a7 7 0 1 1 14 0C19 14.8 12 21 12 21Z', 'M12 12a2.5 2.5 0 1 0 0-5a2.5 2.5 0 1 0 0 5Z'],
  menu: ['M4 7h16M4 12h16M4 17h16'],
  phone: [
    'M6.5 4h2.6l1.4 4-2 1.3a11 11 0 0 0 6.2 6.2l1.3-2 4 1.4v2.6a2.5 2.5 0 0 1-2.5 2.5C10.6 20 4 13.4 4 6.5A2.5 2.5 0 0 1 6.5 4Z',
  ],
  shield: ['M12 3l7 3v5c0 4.5-3 8.2-7 10c-4-1.8-7-5.5-7-10V6l7-3Z', 'M9 12l2 2 4-4'],
  sliders: ['M4 7h9M17 7h3M4 17h3M11 17h9', 'M15 5v4M9 15v4'],
  ticket: [
    'M4 7a2 2 0 0 1 2-2h12a2 2 0 0 1 2 2v2.5a2.5 2.5 0 0 0 0 5V17a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2v-2.5a2.5 2.5 0 0 0 0-5Z',
    'M10 12h4',
  ],
  user: ['M12 12a4 4 0 1 0 0-8a4 4 0 1 0 0 8Z', 'M4.5 20c1.2-3.5 4-5 7.5-5s6.3 1.5 7.5 5'],
} as const satisfies Record<string, readonly string[]>;

export type IconName = keyof typeof ICONS;

/** Icons that point "forward" and must mirror in right-to-left layouts. */
const DIRECTIONAL: ReadonlySet<IconName> = new Set<IconName>(['arrow-forward']);

/** Decorative icon. Always aria-hidden: the surrounding text must carry the meaning. */
@Component({
  selector: 'dc-icon',
  template: `
    <svg
      viewBox="0 0 24 24"
      [attr.width]="size()"
      [attr.height]="size()"
      fill="none"
      stroke="currentColor"
      stroke-width="1.75"
      stroke-linecap="round"
      stroke-linejoin="round"
      focusable="false"
      aria-hidden="true"
      [class.dc-icon--directional]="directional()"
    >
      @for (d of paths(); track $index) {
        <path [attr.d]="d" />
      }
    </svg>
  `,
  styles: `
    :host {
      display: inline-flex;
      flex: none;
      line-height: 0;
    }
  `,
  host: { 'aria-hidden': 'true' },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Icon {
  readonly name = input.required<IconName>();
  readonly size = input(24);

  protected readonly paths = computed(() => ICONS[this.name()]);
  protected readonly directional = computed(() => DIRECTIONAL.has(this.name()));
}
