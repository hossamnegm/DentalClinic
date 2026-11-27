import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter, Router } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../app.routes';
import { provideBrand } from '../core/brand/provide-brand';
import { TEST_SESSION, navigateAs } from '../testing/admin-testing';

/** Landmarks, skip link and keyboard behaviour of the public and admin shells. */
describe('layouts', () => {
  let harness: RouterTestingHarness;

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [provideRouter(routes), provideBrand(), provideHttpClient(), provideHttpClientTesting()],
    });
    harness = await RouterTestingHarness.create();
  });

  const root = () => harness.fixture.nativeElement as HTMLElement;
  const query = <T extends Element = HTMLElement>(selector: string) => root().querySelector<T>(selector);
  const settle = async () => {
    harness.fixture.detectChanges();
    await harness.fixture.whenStable();
  };
  const pressEscape = () => document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));

  describe('public layout', () => {
    beforeEach(async () => {
      await harness.navigateByUrl('/book');
      // /book loads the public catalog; answer it so the app becomes stable.
      TestBed.tick();
      for (const request of TestBed.inject(HttpTestingController).match(() => true)) {
        request.flush({ items: [] });
      }
    });

    it('has header, labelled navigation, a focusable main and a footer', () => {
      expect(query('header')).not.toBeNull();
      expect(query('nav#public-nav')?.getAttribute('aria-label')).toBe('القائمة الرئيسية');
      expect(query('main#main-content')?.getAttribute('tabindex')).toBe('-1');
      expect(query('footer')).not.toBeNull();
    });

    it('starts with a skip link that focuses main without leaving the page', async () => {
      const skip = query('dc-public-layout')!.firstElementChild as HTMLAnchorElement;
      expect(skip.classList).toContain('dc-skip-link');

      skip.click();
      await settle();

      expect(document.activeElement).toBe(query('main'));
      expect(TestBed.inject(Router).url).toBe('/book');
    });

    it('marks the current page in the navigation', () => {
      const current = query('nav#public-nav [aria-current="page"]');
      expect(current?.getAttribute('href')).toBe('/book');
    });

    it('opens and closes the mobile menu with the toggle button and Escape', async () => {
      const toggle = query<HTMLButtonElement>('button[aria-controls="public-nav"]')!;
      // jsdom applies the desktop media query (the toggle is display:none there), so it refuses real focus.
      const focus = vi.spyOn(toggle, 'focus');
      expect(toggle.getAttribute('aria-expanded')).toBe('false');
      expect(toggle.textContent).toContain('فتح القائمة');

      toggle.click();
      await settle();
      expect(toggle.getAttribute('aria-expanded')).toBe('true');
      expect(query('nav#public-nav')?.classList).toContain('is-open');

      pressEscape();
      await settle();
      expect(toggle.getAttribute('aria-expanded')).toBe('false');
      expect(focus).toHaveBeenCalled();
    });

    it('closes the mobile menu after navigating', async () => {
      query<HTMLButtonElement>('button[aria-controls="public-nav"]')!.click();
      await settle();

      await harness.navigateByUrl('/');
      await settle();

      expect(query('button[aria-controls="public-nav"]')?.getAttribute('aria-expanded')).toBe('false');
    });
  });

  describe('admin layout', () => {
    beforeEach(async () => {
      await navigateAs(harness, '/admin', TEST_SESSION);
      for (const request of TestBed.inject(HttpTestingController).match('/api/admin/appointments?limit=100')) {
        request.flush({ from: '2030-01-05', to: '2030-01-11', timeZone: 'Africa/Cairo', items: [], nextCursor: null });
      }
      await settle();
    });

    it('is the real, signed-in portal: no preview banner, the user and a sign-out button in the top bar', () => {
      expect(query('[role="note"]')).toBeNull();
      expect(root().textContent).not.toContain('معاينة');
      expect(query('.topbar')?.textContent).toContain('Test Owner');
      expect(query('.topbar button.topbar__logout')?.textContent).toContain('تسجيل الخروج');
      expect(query('main#admin-main')?.getAttribute('tabindex')).toBe('-1');
    });

    it('links to the dashboard, appointments, clinic pages, booking settings and the public site; upcoming sections are disabled, not links', () => {
      const nav = query('nav#admin-nav')!;
      const hrefs = [...nav.querySelectorAll('a')].map((a) => a.getAttribute('href'));
      expect(hrefs).toEqual(['/admin', '/admin/appointments', '/admin/reports', '/admin/doctors', '/admin/services', '/admin/booking-settings', '/']);
      expect(nav.querySelector('[aria-current="page"]')?.getAttribute('href')).toBe('/admin');

      const disabled = [...nav.querySelectorAll('[aria-disabled="true"]')];
      expect(disabled.length).toBe(1);
      for (const item of disabled) {
        expect(item.tagName).not.toBe('A');
        expect(item.hasAttribute('tabindex')).toBe(false);
        expect(item.textContent).toContain('قريبًا');
      }
    });

    it('toggles the admin menu and closes it with Escape', async () => {
      const toggle = query<HTMLButtonElement>('button[aria-controls="admin-nav"]')!;
      const focus = vi.spyOn(toggle, 'focus');

      toggle.click();
      await settle();
      expect(toggle.getAttribute('aria-expanded')).toBe('true');

      pressEscape();
      await settle();
      expect(toggle.getAttribute('aria-expanded')).toBe('false');
      expect(focus).toHaveBeenCalled();
    });
  });
});
