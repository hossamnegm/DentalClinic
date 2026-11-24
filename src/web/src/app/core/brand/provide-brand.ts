import { EnvironmentProviders, makeEnvironmentProviders } from '@angular/core';
import { TitleStrategy } from '@angular/router';
import { BRAND, BrandConfig, DEFAULT_BRAND } from './brand.config';
import { BrandTitleStrategy } from './brand-title-strategy';

/** Registers the clinic identity and the branded document-title strategy. */
export function provideBrand(brand: BrandConfig = DEFAULT_BRAND): EnvironmentProviders {
  return makeEnvironmentProviders([
    { provide: BRAND, useValue: brand },
    { provide: TitleStrategy, useClass: BrandTitleStrategy },
  ]);
}
