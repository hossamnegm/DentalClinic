import { inject, Injectable } from '@angular/core';
import { Title } from '@angular/platform-browser';
import { RouterStateSnapshot, TitleStrategy } from '@angular/router';
import { PageMetadata } from '../seo/page-metadata';
import { BRAND } from './brand.config';

/**
 * Builds document titles as "<page title> | <clinic name>", or just the clinic name for pages without a
 * route title, and applies the page metadata. Route tables therefore never repeat the clinic name.
 */
@Injectable()
export class BrandTitleStrategy extends TitleStrategy {
  private readonly title = inject(Title);
  private readonly brand = inject(BRAND);
  private readonly metadata = inject(PageMetadata);

  override updateTitle(snapshot: RouterStateSnapshot): void {
    const pageTitle = this.buildTitle(snapshot);
    const title = pageTitle ? `${pageTitle} | ${this.brand.name}` : this.brand.name;
    this.title.setTitle(title);
    this.metadata.apply(title, snapshot);
  }
}
