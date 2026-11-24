import { ChangeDetectionStrategy, Component } from '@angular/core';
import { EmptyState } from '../../../shared/ui/empty-state/empty-state';
import { Icon, IconName } from '../../../shared/ui/icon/icon';
import { SectionHeading } from '../../../shared/ui/section-heading/section-heading';

interface PlannedModule {
  readonly icon: IconName;
  readonly title: string;
  readonly text: string;
}

/** Admin capabilities from docs/PRD.md, described as planned. No numbers, metrics or records are shown. */
const PLANNED_MODULES: readonly PlannedModule[] = [
  { icon: 'calendar', title: 'المواعيد', text: 'تقويم المواعيد وقائمتها، وتسجيل الحضور وتحديث حالة الموعد والإلغاء.' },
  { icon: 'clipboard', title: 'الأطباء والخدمات', text: 'الخدمات ومددها وأوقات الفاصل، والأطباء الذين يقدّمون كل خدمة.' },
  { icon: 'clock', title: 'ساعات العمل والإجازات', text: 'الجدول الأسبوعي والاستراحات وأيام الإغلاق وحجب الأوقات يدويًا.' },
  { icon: 'bell', title: 'الإشعارات', text: 'رسائل تأكيد الحجز للمرضى عبر مزوّد رسائل يُحدَّد لاحقًا.' },
];

/** Admin home. Data-free until admin authentication and backend authorization exist (DEC-007). */
@Component({
  selector: 'dc-admin-dashboard-page',
  imports: [EmptyState, Icon, SectionHeading],
  template: `
    <div class="page">
      <dc-section-heading
        [level]="1"
        eyebrow="الإدارة"
        title="لوحة الإدارة"
        lead="من هنا ستُدار مواعيد العيادة وإعداداتها بعد تفعيل تسجيل دخول الإدارة."
      />

      <div class="layout">
        <section class="dc-card" aria-labelledby="today-title">
          <h2 id="today-title" class="dc-card__title">مواعيد اليوم</h2>
          <dc-empty-state icon="calendar" title="لا توجد بيانات للعرض" [headingLevel]="3" [plain]="true">
            <p>ستظهر مواعيد اليوم هنا بعد تفعيل تسجيل الدخول والصلاحيات. لا تتصل هذه الصفحة بأي بيانات حاليًا.</p>
          </dc-empty-state>
        </section>

        <section class="dc-card" aria-labelledby="modules-title">
          <h2 id="modules-title" class="dc-card__title">الأقسام القادمة</h2>
          <ul class="modules">
            @for (module of modules; track module.title) {
              <li class="module">
                <span class="dc-icon-tile"><dc-icon [name]="module.icon" /></span>
                <div>
                  <h3 class="module__title">
                    {{ module.title }}
                    <span class="dc-badge dc-badge--neutral">قريبًا</span>
                  </h3>
                  <p>{{ module.text }}</p>
                </div>
              </li>
            }
          </ul>
        </section>
      </div>
    </div>
  `,
  styles: `
    .page {
      display: grid;
      gap: var(--dc-space-6);
    }
    .layout {
      display: grid;
      gap: var(--dc-space-5);
      align-items: start;

      @media (min-width: 80rem) {
        grid-template-columns: minmax(0, 1.3fr) minmax(0, 1fr);
      }
    }
    .dc-card {
      display: grid;
      gap: var(--dc-space-4);
      min-inline-size: 0;
    }
    .modules {
      display: grid;
      gap: var(--dc-space-4);
      list-style: none;
    }
    .module {
      display: flex;
      align-items: flex-start;
      gap: var(--dc-space-4);

      p {
        color: var(--dc-color-text-muted);
        font-size: var(--dc-text-sm);
      }
    }
    .module__title {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: var(--dc-space-2);
      font-size: var(--dc-text-base);
    }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminDashboardPage {
  protected readonly modules = PLANNED_MODULES;
}
