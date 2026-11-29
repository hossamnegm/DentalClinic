import { ViewportScroller } from '@angular/common';
import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, inject, signal, viewChild } from '@angular/core';
import { NavigationEnd, NavigationSkipped, Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { filter } from 'rxjs';
import { BRAND } from '../../core/brand/brand.config';
import { BrandLogo } from '../../shared/ui/brand-logo/brand-logo';
import { CallLink } from '../../shared/ui/call-link/call-link';
import { ContactPhones } from '../../shared/ui/contact-phones/contact-phones';
import { Icon } from '../../shared/ui/icon/icon';
import { MapLink } from '../../shared/ui/map-link/map-link';

interface NavLink {
  readonly path: string;
  readonly label: string;
  /** Shown in the header as the primary button instead of a plain link. */
  readonly action?: boolean;
}

/** The public pages, in the order of the header and the footer. */
export const PUBLIC_NAV: readonly NavLink[] = [
  { path: '/', label: 'الرئيسية' },
  { path: '/doctor', label: 'الطبيب' },
  { path: '/services', label: 'الخدمات' },
  { path: '/book', label: 'حجز موعد', action: true },
  { path: '/manage-booking', label: 'إدارة الحجز' },
  { path: '/contact', label: 'تواصل معنا' },
  { path: '/privacy', label: 'الخصوصية' },
];

/** Shell for patient-facing pages: sticky header with responsive navigation, main content, footer. */
@Component({
  selector: 'dc-public-layout',
  imports: [RouterOutlet, RouterLink, RouterLinkActive, BrandLogo, CallLink, ContactPhones, Icon, MapLink],
  templateUrl: './public-layout.html',
  styleUrl: './public-layout.scss',
  host: { '(document:keydown.escape)': 'closeMenu(true)' },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class PublicLayout {
  protected readonly brand = inject(BRAND);
  protected readonly nav = PUBLIC_NAV;
  protected readonly pageLinks = PUBLIC_NAV.filter((link) => !link.action);
  protected readonly actionLinks = PUBLIC_NAV.filter((link) => link.action);
  protected readonly menuOpen = signal(false);

  private readonly header = viewChild.required<ElementRef<HTMLElement>>('header');
  private readonly main = viewChild.required<ElementRef<HTMLElement>>('main');
  private readonly menuToggle = viewChild.required<ElementRef<HTMLButtonElement>>('menuToggle');

  constructor() {
    // In-page links (for example "/#how-it-works") must land below the sticky header.
    inject(ViewportScroller).setOffset(() => [0, (this.header().nativeElement.offsetHeight || 0) + 16]);

    // The page shown before the current navigation. Null until the navigation that created this shell completes: on
    // first load, or on arrival from the admin portal, focus stays where the browser puts it.
    let currentPath: string | null = null;
    const subscription = inject(Router)
      .events.pipe(filter((e) => e instanceof NavigationEnd || e instanceof NavigationSkipped))
      .subscribe((event) => {
        if (event instanceof NavigationSkipped) {
          this.closeMenu(true); // a link to the page already shown
          return;
        }
        this.menuOpen.set(false);
        const path = pathOf(event.urlAfterRedirects);
        // A new page moves focus to <main>, so keyboard and screen-reader users start at its content instead of on a
        // link that may just have been hidden with the mobile menu. Not on first load, not for in-page anchors.
        if (currentPath !== null && path !== currentPath) this.main().nativeElement.focus({ preventScroll: true });
        currentPath = path;
      });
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

function pathOf(url: string): string {
  return url.split(/[?#]/)[0];
}
