import { inject, Injectable } from '@angular/core';
import { Meta } from '@angular/platform-browser';
import { ActivatedRouteSnapshot, RouterStateSnapshot } from '@angular/router';
import { BRAND, BrandConfig } from '../brand/brand.config';

/** Search and sharing metadata of a route, set as route data under {@link SEO_DATA_KEY}. */
export interface PageSeo {
  /** Factual description composed from the approved brand facts only. */
  readonly description?: (brand: BrandConfig) => string;
  /** Private or utility pages that search engines must not index. Inherited by child routes. */
  readonly noIndex?: boolean;
}

export const SEO_DATA_KEY = 'seo';

/**
 * Keeps the document metadata in step with the active route: description, social (Open Graph / Twitter) tags and
 * robots. It deliberately sets no canonical URL, no page URL and no share image: no domain or photo is approved.
 */
@Injectable({ providedIn: 'root' })
export class PageMetadata {
  private readonly meta = inject(Meta);
  private readonly brand = inject(BRAND);

  apply(title: string, snapshot: RouterStateSnapshot): void {
    const seo = collectSeo(snapshot.root);
    const description = seo.description?.(this.brand) ?? this.brand.description;

    this.meta.updateTag({ name: 'description', content: description });
    this.meta.updateTag({ property: 'og:type', content: 'website' });
    this.meta.updateTag({ property: 'og:locale', content: 'ar_EG' });
    this.meta.updateTag({ property: 'og:site_name', content: this.brand.name });
    this.meta.updateTag({ property: 'og:title', content: title });
    this.meta.updateTag({ property: 'og:description', content: description });
    this.meta.updateTag({ name: 'twitter:card', content: 'summary' });

    if (seo.noIndex) this.meta.updateTag({ name: 'robots', content: 'noindex, nofollow' });
    else this.meta.removeTag("name='robots'");
  }
}

/** Walks the active route chain: the deepest description wins, `noIndex` anywhere on the way applies. */
function collectSeo(root: ActivatedRouteSnapshot): PageSeo {
  let result: PageSeo = {};
  for (let route: ActivatedRouteSnapshot | null = root; route; route = route.firstChild) {
    const seo = route.data[SEO_DATA_KEY] as PageSeo | undefined;
    if (seo) {
      result = {
        description: seo.description ?? result.description,
        noIndex: result.noIndex || seo.noIndex,
      };
    }
  }
  return result;
}
