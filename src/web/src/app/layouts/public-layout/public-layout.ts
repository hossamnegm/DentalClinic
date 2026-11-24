import { ViewportScroller } from '@angular/common';
import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, inject, signal, viewChild } from '@angular/core';
import { NavigationEnd, Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { filter } from 'rxjs';
import { BRAND, telUri } from '../../core/brand/brand.config';
import { BrandLogo } from '../../shared/ui/brand-logo/brand-logo';
import { Icon } from '../../shared/ui/icon/icon';

/** Shell for patient-facing pages: sticky header with responsive navigation, main content, footer. */
@Component({
  selector: 'dc-public-layout',
  imports: [RouterOutlet, RouterLink, RouterLinkActive, BrandLogo, Icon],
  templateUrl: './public-layout.html',
  styleUrl: './public-layout.scss',
  host: { '(document:keydown.escape)': 'closeMenu(true)' },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class PublicLayout {
  protected readonly brand = inject(BRAND);
  protected readonly phoneUri = telUri(this.brand.phoneE164);
  protected readonly currentYear = new Date().getFullYear();
  protected readonly menuOpen = signal(false);

  private readonly header = viewChild.required<ElementRef<HTMLElement>>('header');
  private readonly main = viewChild.required<ElementRef<HTMLElement>>('main');
  private readonly menuToggle = viewChild.required<ElementRef<HTMLButtonElement>>('menuToggle');

  constructor() {
    // In-page links (for example "/#how-it-works") must land below the sticky header.
    inject(ViewportScroller).setOffset(() => [0, (this.header().nativeElement.offsetHeight || 0) + 16]);

    const subscription = inject(Router)
      .events.pipe(filter((e) => e instanceof NavigationEnd))
      .subscribe(() => this.menuOpen.set(false));
    inject(DestroyRef).onDestroy(() => subscription.unsubscribe());
  }

  protected toggleMenu(): void {
    this.menuOpen.update((open) => !open);
  }

  protected closeMenu(returnFocus: boolean): void {
    if (!this.menuOpen()) return;
    this.menuOpen.set(false);
    if (returnFocus) this.menuToggle().nativeElement.focus();
  }

  /**
   * Moves focus to <main> without changing the URL. A plain "#main-content" href would resolve against
   * <base href="/"> and leave the current page on routes other than "/".
   */
  protected skipToContent(event: Event): void {
    event.preventDefault();
    this.main().nativeElement.focus(); // focusing also scrolls it into view
  }
}
