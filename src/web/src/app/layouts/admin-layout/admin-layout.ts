import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, inject, signal, viewChild } from '@angular/core';
import { NavigationEnd, Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { filter } from 'rxjs';
import { BRAND } from '../../core/brand/brand.config';
import { BrandLogo } from '../../shared/ui/brand-logo/brand-logo';
import { Icon, IconName } from '../../shared/ui/icon/icon';

/** Admin areas planned in docs/PRD.md. Shown as disabled until admin authentication exists (DEC-007). */
export const UPCOMING_ADMIN_SECTIONS: readonly { readonly icon: IconName; readonly label: string }[] = [
  { icon: 'calendar', label: 'المواعيد' },
  { icon: 'clipboard', label: 'الأطباء والخدمات' },
  { icon: 'clock', label: 'ساعات العمل' },
  { icon: 'bell', label: 'الإشعارات' },
  { icon: 'sliders', label: 'الإعدادات' },
];

/**
 * Shell for the clinic administration portal. It is a data-free preview: there is no login, no route guard
 * and no admin API yet, so it must never load admin data (DEC-007).
 */
@Component({
  selector: 'dc-admin-layout',
  imports: [RouterOutlet, RouterLink, RouterLinkActive, BrandLogo, Icon],
  templateUrl: './admin-layout.html',
  styleUrl: './admin-layout.scss',
  host: { '(document:keydown.escape)': 'closeMenu(true)' },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminLayout {
  protected readonly brand = inject(BRAND);
  protected readonly upcomingSections = UPCOMING_ADMIN_SECTIONS;
  protected readonly menuOpen = signal(false);

  private readonly main = viewChild.required<ElementRef<HTMLElement>>('main');
  private readonly menuToggle = viewChild.required<ElementRef<HTMLButtonElement>>('menuToggle');

  constructor() {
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

  /** Focuses <main> without changing the URL (see PublicLayout.skipToContent). */
  protected skipToContent(event: Event): void {
    event.preventDefault();
    this.main().nativeElement.focus(); // focusing also scrolls it into view
  }
}
