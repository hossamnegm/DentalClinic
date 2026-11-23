import { ChangeDetectionStrategy, Component } from '@angular/core';

/** Admin home placeholder. No data is loaded until admin authentication exists. */
@Component({
  selector: 'dc-admin-dashboard-page',
  template: `
    <h1>لوحة الإدارة</h1>
    <p>ستظهر هنا مواعيد العيادة وإعداداتها.</p>
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminDashboardPage {}
