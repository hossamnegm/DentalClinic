import { ChangeDetectionStrategy, Component } from '@angular/core';
import { RouterLink } from '@angular/router';

@Component({
  selector: 'dc-not-found-page',
  imports: [RouterLink],
  template: `
    <h1>الصفحة غير موجودة</h1>
    <p>لم نتمكن من العثور على الصفحة المطلوبة.</p>
    <a routerLink="/">العودة إلى الرئيسية</a>
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class NotFoundPage {}
