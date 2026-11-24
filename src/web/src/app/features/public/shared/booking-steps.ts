import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { Icon, IconName } from '../../../shared/ui/icon/icon';

interface BookingStep {
  readonly icon: IconName;
  readonly title: string;
  readonly text: string;
}

/**
 * The planned patient booking flow (docs/PRD.md): service, slot, phone verification, confirmation.
 * Informational only: nothing here is interactive.
 */
const STEPS: readonly BookingStep[] = [
  { icon: 'clipboard', title: 'اختر الخدمة', text: 'تصفّح خدمات العيادة ومدة كل خدمة، واختر ما يناسبك.' },
  { icon: 'calendar', title: 'اختر الموعد', text: 'اختر يومًا ووقتًا من المواعيد المتاحة فعليًا في جدول العيادة.' },
  { icon: 'shield', title: 'أكّد رقم هاتفك', text: 'تحقّق من رقم هاتفك، دون الحاجة إلى إنشاء حساب أو كلمة مرور.' },
  { icon: 'ticket', title: 'استلم رقم الحجز', text: 'يُؤكَّد موعدك فور تسجيله، وتحصل على رقم مرجعي لمتابعته.' },
];

@Component({
  selector: 'dc-booking-steps',
  imports: [Icon],
  template: `
    <ol class="steps">
      @for (step of steps; track step.title; let i = $index) {
        <li class="step">
          <span class="dc-icon-tile"><dc-icon [name]="step.icon" /></span>
          <span class="number" aria-hidden="true">{{ i + 1 }}</span>
          <h3 class="title">{{ step.title }}</h3>
          <p class="text">{{ step.text }}</p>
        </li>
      }
    </ol>
  `,
  styles: `
    .steps {
      display: grid;
      gap: var(--dc-space-4);
      list-style: none;

      @media (min-width: 40rem) {
        grid-template-columns: repeat(2, minmax(0, 1fr));
      }
    }
    @media (min-width: 64rem) {
      :host(:not(.is-compact)) .steps {
        grid-template-columns: repeat(4, minmax(0, 1fr));
      }
    }
    .step {
      position: relative;
      display: grid;
      align-content: start;
      gap: var(--dc-space-2);
      padding: var(--dc-space-5);
      border: 1px solid var(--dc-color-border);
      border-radius: var(--dc-radius-lg);
      background: var(--dc-color-surface);
      box-shadow: var(--dc-shadow-sm);
    }
    .number {
      position: absolute;
      inset-block-start: var(--dc-space-4);
      inset-inline-end: var(--dc-space-5);
      color: var(--dc-color-border);
      font-size: 2.5rem;
      font-weight: var(--dc-weight-bold);
      line-height: 1;
    }
    .dc-icon-tile {
      margin-block-end: var(--dc-space-2);
    }
    .title {
      font-size: var(--dc-text-lg);
    }
    .text {
      color: var(--dc-color-text-muted);
      font-size: var(--dc-text-sm);
    }
  `,
  host: { '[class.is-compact]': 'compact()' },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BookingSteps {
  /** At most two columns, for narrower containers. */
  readonly compact = input(false);

  protected readonly steps = STEPS;
}
