import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { SectionHeading } from '../../../shared/ui/section-heading/section-heading';

/** Top of a public content page: breadcrumb and the page's single h1 (same look as /book). */
@Component({
  selector: 'dc-page-header',
  imports: [RouterLink, SectionHeading],
  template: `
    <div class="dc-container inner">
      <nav aria-label="مسار التنقل" class="breadcrumb">
        <ol>
          <li><a routerLink="/">الرئيسية</a></li>
          <li aria-current="page">{{ crumb() }}</li>
        </ol>
      </nav>
      <dc-section-heading [level]="1" [eyebrow]="eyebrow()" [title]="heading()" [lead]="lead()" />
    </div>
  `,
  styles: `
    :host {
      display: block;
      padding-block: var(--dc-space-6) var(--dc-space-7);
      border-block-end: 1px solid var(--dc-color-border);
      background:
        radial-gradient(50rem 20rem at 50% -20%, var(--dc-color-surface-highlight), transparent 70%),
        var(--dc-color-page);
    }
    .inner {
      display: grid;
      gap: var(--dc-space-4);
    }
    .breadcrumb ol {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: var(--dc-space-2);
      color: var(--dc-color-text-muted);
      font-size: var(--dc-text-sm);
      list-style: none;

      li + li::before {
        content: '/';
        margin-inline-end: var(--dc-space-2);
        color: var(--dc-color-border-control);
      }

      a {
        display: inline-flex;
        align-items: center;
        min-block-size: var(--dc-tap-target);
      }
    }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class PageHeader {
  readonly crumb = input.required<string>();
  readonly heading = input.required<string>();
  readonly eyebrow = input<string>();
  readonly lead = input<string>();
}
