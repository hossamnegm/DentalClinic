import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Title } from '@angular/platform-browser';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../../app.routes';
import { TEST_SESSION, navigateAs } from '../../testing/admin-testing';
import { DEFAULT_BRAND } from '../brand/brand.config';
import { provideBrand } from '../brand/provide-brand';

/** Titles, descriptions, social tags and robots for every route; no invented URL or image. */
describe('page metadata', () => {
  let harness: RouterTestingHarness;

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [provideRouter(routes), provideBrand(), provideHttpClient(), provideHttpClientTesting()],
    });
    harness = await RouterTestingHarness.create();
  });

  afterEach(() => TestBed.inject(HttpTestingController).match(() => true));

  const content = (selector: string) => document.head.querySelector(selector)?.getAttribute('content') ?? null;
  const all = (selector: string) => document.head.querySelectorAll(selector).length;

  function expectNoInventedUrlOrImage(): void {
    expect(all('link[rel="canonical"]')).toBe(0);
    expect(all('meta[property="og:url"], meta[property="og:image"], meta[name="twitter:image"]')).toBe(0);
    expect(all('script[type="application/ld+json"]')).toBe(0);
  }

  it('gives every indexable public page a unique title and factual description, mirrored in the social tags', async () => {
    const titles = new Set<string>();
    const descriptions = new Set<string>();
    const pages = ['/', '/doctor', '/services', '/book', '/contact', '/privacy'];

    for (const url of pages) {
      await harness.navigateByUrl(url);
      const title = TestBed.inject(Title).getTitle();
      const description = content('meta[name="description"]')!;

      expect(title, url).toContain(DEFAULT_BRAND.name);
      expect(description, url).toContain(DEFAULT_BRAND.name);
      expect(content('meta[property="og:title"]'), url).toBe(title);
      expect(content('meta[property="og:description"]'), url).toBe(description);
      expect(content('meta[property="og:site_name"]'), url).toBe(DEFAULT_BRAND.name);
      expect(content('meta[property="og:type"]'), url).toBe('website');
      expect(content('meta[property="og:locale"]'), url).toBe('ar_EG');
      expect(content('meta[name="twitter:card"]'), url).toBe('summary');
      expect(all('meta[name="robots"]'), url).toBe(0);
      // Each tag exists once: updating never piles up duplicates.
      expect(all('meta[name="description"]'), url).toBe(1);
      expect(all('meta[property="og:title"]'), url).toBe(1);
      expectNoInventedUrlOrImage();
      titles.add(title);
      descriptions.add(description);
    }

    expect(titles.size).toBe(pages.length);
    expect(descriptions.size).toBe(pages.length);
  });

  it('keeps private and utility pages out of search engines, and lifts that again on a public page', async () => {
    for (const url of ['/manage-booking', '/no-such-page']) {
      await harness.navigateByUrl(url);
      expect(content('meta[name="robots"]'), url).toBe('noindex, nofollow');
      expectNoInventedUrlOrImage();
    }

    await navigateAs(harness, '/admin/login', null);
    expect(content('meta[name="robots"]')).toBe('noindex, nofollow');

    await harness.navigateByUrl('/contact');
    expect(content('meta[name="robots"]')).toBeNull();
  });

  it('keeps signed-in admin pages out of search engines too', async () => {
    await navigateAs(harness, '/admin', TEST_SESSION);

    expect(content('meta[name="robots"]')).toBe('noindex, nofollow');
    expect(TestBed.inject(Title).getTitle()).toBe(`لوحة الإدارة | ${DEFAULT_BRAND.name}`);
  });
});
