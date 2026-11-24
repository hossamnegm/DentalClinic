import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, inject, signal, viewChild } from '@angular/core';
import { NavigationEnd, Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { filter } from 'rxjs';
import { BRAND } from '../../core/brand/brand.config';
import { AdminAuth } from '../../features/admin/auth/admin-auth';
import { BrandLogo } from '../../shared/ui/brand-logo/brand-logo';
import { Icon, IconName } from '../../shared/ui/icon/icon';

/** Admin areas planned in docs/PRD.md that do not exist yet. Shown as disabled, never as links. */
export const UPCOMING_ADMIN_SECTIONS: readonly { readonly icon: IconName; readonly label: string }[] = [
  { icon: 'clipboard', label: 'الأطباء والخدمات' },
  { icon: 'clock', label: 'ساعات العمل' },
  { icon: 'bell', label: 'الإشعارات' },
  { icon: 'sliders', label: 'الإعدادات' },
];

/**
 * Shell for the signed-in clinic administration portal (behind adminAuthGuard; the server authorizes every admin
 * API call regardless). Shows who is signed in and offers sign-out, which revokes the server session and clears
 * private data from memory.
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
  protected readonly auth = inject(AdminAuth);
  protected readonly signingOut = signal(false);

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

  protected async signOut(): Promise<void> {
    if (this.signingOut()) return;
    this.signingOut.set(true);
    await this.auth.logout();
  }

  /** Focuses <main> without changing the URL (see PublicLayout.skipToContent). */
  protected skipToContent(event: Event): void {
    event.preventDefault();
    this.main().nativeElement.focus(); // focusing also scrolls it into view
  }
}
