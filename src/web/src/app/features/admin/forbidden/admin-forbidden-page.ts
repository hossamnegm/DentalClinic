import { ChangeDetectionStrategy, Component } from '@angular/core';
import { RouterLink } from '@angular/router';
import { EmptyState } from '../../../shared/ui/empty-state/empty-state';

/** "No permission" page (EDHR-002A): requests no data. */
@Component({
  selector: 'dc-admin-forbidden-page',
  imports: [EmptyState, RouterLink],
  template: `
    <dc-empty-state icon="lock" title="لا تملك صلاحية لهذه الصفحة" [headingLevel]="1">
      <p>حسابك لا يتيح هذا القسم. إن كنت تحتاجه فتواصل مع مالك العيادة.</p>
      <a dcEmptyStateActions class="dc-btn dc-btn--secondary" routerLink="/admin">العودة إلى لوحة الإدارة</a>
    </dc-empty-state>
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminForbiddenPage {}
