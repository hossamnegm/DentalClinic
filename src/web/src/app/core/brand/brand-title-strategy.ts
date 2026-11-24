import { inject, Injectable } from '@angular/core';
import { Title } from '@angular/platform-browser';
import { RouterStateSnapshot, TitleStrategy } from '@angular/router';
import { BRAND } from './brand.config';

/**
 * Builds document titles as "<page title> | <clinic name>", or just the clinic name for pages without a
 * route title. Route tables therefore never repeat the clinic name.
 */
@Injectable()
export class BrandTitleStrategy extends TitleStrategy {
  private readonly title = inject(Title);
  private readonly brand = inject(BRAND);

  override updateTitle(snapshot: RouterStateSnapshot): void {
    const pageTitle = this.buildTitle(snapshot);
    this.title.setTitle(pageTitle ? `${pageTitle} | ${this.brand.name}` : this.brand.name);
  }
}
