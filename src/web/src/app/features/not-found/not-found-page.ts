import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { EmptyState } from '../../shared/ui/empty-state/empty-state';

/** Shared 404 page. The route table passes where "back" should go (public site or admin portal). */
@Component({
  selector: 'dc-not-found-page',
  imports: [RouterLink, EmptyState],
  template: `
    <div class="dc-container page">
      <dc-empty-state icon="info" title="الصفحة غير موجودة" [headingLevel]="1">
        <p>لم نتمكن من العثور على الصفحة المطلوبة. ربما تغيّر الرابط أو كُتب بشكل غير صحيح.</p>
        <div dcEmptyStateActions>
          <a class="dc-btn dc-btn--primary" [routerLink]="link()">{{ label() }}</a>
        </div>
      </dc-empty-state>
    </div>
  `,
  styles: `
    .page {
      padding-block: var(--dc-section-space);
    }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class NotFoundPage {
  /**
   * Bound from route data (withComponentInputBinding). Routes without that data bind `undefined`,
   * so the defaults live in the computed values rather than in the inputs.
   */
  readonly backLink = input<string>();
  readonly backLabel = input<string>();

  protected readonly link = computed(() => this.backLink() ?? '/');
  protected readonly label = computed(() => this.backLabel() ?? 'العودة إلى الرئيسية');
}
