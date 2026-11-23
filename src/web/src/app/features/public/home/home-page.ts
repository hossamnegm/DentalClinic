import { ChangeDetectionStrategy, Component } from '@angular/core';
import { RouterLink } from '@angular/router';

/** Public landing page placeholder. Real clinic content is pending owner input. */
@Component({
  selector: 'dc-home-page',
  imports: [RouterLink],
  template: `
    <section class="dc-hero">
      <h1>عيادة الأسنان</h1>
      <p>احجز موعدك بسهولة من هاتفك.</p>
      <a class="dc-hero__cta" routerLink="/book">احجز موعدًا</a>
    </section>
  `,
  styles: `
    .dc-hero {
      padding-block: var(--dc-space-5);
    }
    h1 {
      margin-block: 0 var(--dc-space-2);
      font-size: clamp(1.75rem, 6vw, 2.5rem);
    }
    p {
      margin-block: 0 var(--dc-space-4);
      color: var(--dc-color-text-muted);
    }
    .dc-hero__cta {
      display: inline-flex;
      align-items: center;
      min-block-size: var(--dc-tap-target);
      padding-inline: var(--dc-space-4);
      border-radius: var(--dc-radius);
      background: var(--dc-color-primary);
      color: var(--dc-color-primary-contrast);
      text-decoration: none;
    }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class HomePage {}
