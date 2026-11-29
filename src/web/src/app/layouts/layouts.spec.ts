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
  /** Navigates within the public site and answers what the new page reads, so the app becomes stable again. */
  async function visit(url: string): Promise<void> {
    await harness.navigateByUrl(url);
    TestBed.tick();
    for (const request of TestBed.inject(HttpTestingController).match(() => true)) {
      if (!request.cancelled) request.flush({ items: [] });
    }
    await settle();
  }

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

    it('marks the current page in the navigation', async () => {
      const current = query('nav#public-nav [aria-current="page"]');
      expect(current?.getAttribute('href')).toBe('/book');

      await visit('/contact');
      expect([...root().querySelectorAll('nav#public-nav [aria-current="page"]')].map((a) => a.getAttribute('href'))).toEqual([
        '/contact',
      ]);
    });

    it('links every public page from the header and the footer, the footer including privacy and both numbers', () => {
      const hrefs = (selector: string) => [...root().querySelectorAll(`${selector} a`)].map((a) => a.getAttribute('href'));
      const pages = ['/', '/doctor', '/services', '/manage-booking', '/contact', '/privacy'];

      expect(hrefs('nav#public-nav')).toEqual([...pages, '/book', 'tel:+201016033698']);
      expect(hrefs('footer nav')).toEqual(['/', '/doctor', '/services', '/book', '/manage-booking', '/contact', '/privacy']);
      expect(hrefs('footer')).toEqual(expect.arrayContaining(['tel:+201016033698', 'tel:+201025937307']));
      expect(query('footer')?.textContent).toContain('عيادة د/ أحمد هاشم للأسنان');
      expect(query('footer [lang="en"]')?.textContent).toBe('Ahmed Hashem Dental Clinic');
      expect(query('footer')?.textContent).toContain('لا يعني رقم الطوارئ والتواصل توفّر خدمة على مدار الساعة');
      expect(query('footer')?.textContent).not.toContain('©'); // copyright wording is not approved yet
    });

    it('moves focus to the new page after navigating, but not on load or for in-page anchors', async () => {
      const main = query('main#main-content')!;
      expect(document.activeElement).not.toBe(main); // the first page load keeps the browser's focus

      await visit('/privacy');
      expect(document.activeElement).toBe(main);

      const footerLink = query<HTMLAnchorElement>('footer nav a')!;
      footerLink.focus();
      await visit('/privacy#privacy-booking');
      expect(document.activeElement).toBe(footerLink);
    });

    it('closes the open menu and returns focus to the toggle when the current page is chosen again', async () => {
      const toggle = query<HTMLButtonElement>('button[aria-controls="public-nav"]')!;
      const focus = vi.spyOn(toggle, 'focus');
      toggle.click();
      await settle();

      await TestBed.inject(Router).navigateByUrl('/book'); // already there: the navigation is skipped
      await settle();

      expect(toggle.getAttribute('aria-expanded')).toBe('false');
      expect(focus).toHaveBeenCalled();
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

      await visit('/');

      expect(query('button[aria-controls="public-nav"]')?.getAttribute('aria-expanded')).toBe('false');
    });
  });

  describe('between the admin portal and the public site', () => {
    it('opens the public site from the admin portal without errors, leaving focus to the browser', async () => {
      const errors = vi.spyOn(console, 'error');
      await navigateAs(harness, '/admin', TEST_SESSION);

      query<HTMLAnchorElement>('nav#admin-nav a[href="/"]')!.click();
      TestBed.tick();
      await new Promise((resolve) => setTimeout(resolve, 20));
      for (const request of TestBed.inject(HttpTestingController).match(() => true)) {
        if (!request.cancelled) request.flush({ items: [] });
      }
      await settle();

      expect(TestBed.inject(Router).url).toBe('/');
      expect(query('dc-public-layout main h1')?.textContent).toContain('عيادة د/ أحمد هاشم للأسنان');
      expect(document.activeElement).not.toBe(query('main#main-content'));
      expect(errors).not.toHaveBeenCalled();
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
