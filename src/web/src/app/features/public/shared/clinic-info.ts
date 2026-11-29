import { ChangeDetectionStrategy, Component, inject, input } from '@angular/core';
import { BRAND } from '../../../core/brand/brand.config';
import { clockTime, weekdaysLabel } from '../../../core/brand/opening-hours';
import { ContactPhones } from '../../../shared/ui/contact-phones/contact-phones';
import { Icon, IconName } from '../../../shared/ui/icon/icon';
import { MapLink } from '../../../shared/ui/map-link/map-link';

interface InfoCard {
  readonly id: 'address' | 'phones' | 'hours';
  readonly icon: IconName;
  readonly title: string;
}

const CARDS: readonly InfoCard[] = [
  { id: 'address', icon: 'map-pin', title: 'العنوان' },
  { id: 'phones', icon: 'phone', title: 'أرقام الهاتف' },
  { id: 'hours', icon: 'clock', title: 'مواعيد العمل' },
];

/** Where the clinic is, how to call it and its normal week, from the approved brand facts. */
@Component({
  selector: 'dc-clinic-info',
  imports: [Icon, ContactPhones, MapLink],
  template: `
    <ul class="cards">
      @for (card of cards; track card.id) {
        <li class="dc-card card">
          <span class="dc-icon-tile"><dc-icon [name]="card.icon" /></span>
          @if (headingLevel() === 2) {
            <h2 class="card__title">{{ card.title }}</h2>
          } @else {
            <h3 class="card__title">{{ card.title }}</h3>
          }
          @switch (card.id) {
            @case ('address') {
              <address>{{ brand.address }}</address>
              <dc-map-link />
            }
            @case ('phones') {
              <dc-contact-phones />
            }
            @case ('hours') {
              <dl class="hours">
                @for (row of week; track row.days) {
                  <div>
                    <dt>{{ row.days }}</dt>
                    <dd>
                      @if (row.open; as open) {
                        من <span class="dc-ltr">{{ open.from.digits }}</span> {{ open.from.period }} إلى
                        <span class="dc-ltr">{{ open.to.digits }}</span> {{ open.to.period }}
                      } @else {
                        مغلق
                      }
                    </dd>
                  </div>
                }
              </dl>
              <p class="note">
                {{ brand.openingHours.timeZoneLabel }}. هذه مواعيد العمل المعتادة؛ المواعيد المتاحة للحجز يحددها نظام
                العيادة، وقد تختلف بسبب الإجازات أو الإغلاقات أو الحجوزات القائمة.
              </p>
            }
          }
        </li>
      }
    </ul>
  `,
  styles: `
    .cards {
      display: grid;
      gap: var(--dc-space-4);
      list-style: none;

      @media (min-width: 64rem) {
        grid-template-columns: repeat(3, minmax(0, 1fr));
      }
    }
    .card {
      display: grid;
      align-content: start;
      justify-items: start;
      gap: var(--dc-space-3);
      min-inline-size: 0;
    }
    .card__title {
      font-size: var(--dc-text-lg);
    }
    address {
      font-style: normal;
    }
    .hours {
      display: grid;
      justify-self: stretch;
      gap: var(--dc-space-2);
      margin: 0;

      div {
        display: flex;
        flex-wrap: wrap;
        justify-content: space-between;
        gap: var(--dc-space-1) var(--dc-space-3);
        padding-block-end: var(--dc-space-2);
        border-block-end: 1px solid var(--dc-color-border);
      }

      dt {
        color: var(--dc-color-heading);
        font-weight: var(--dc-weight-semibold);
      }

      dd {
        margin: 0;
      }
    }
    .note {
      color: var(--dc-color-text-muted);
      font-size: var(--dc-text-sm);
    }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ClinicInfo {
  protected readonly brand = inject(BRAND);
  protected readonly cards = CARDS;

  protected readonly week = this.brand.openingHours.week.map((row) => ({
    days: weekdaysLabel(row.weekdays),
    open: row.open ? { from: clockTime(row.open.from), to: clockTime(row.open.to) } : null,
  }));

  /** 2 directly under a page's h1, 3 inside a titled section. */
  readonly headingLevel = input<2 | 3>(3);
}
