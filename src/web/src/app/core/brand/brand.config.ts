import { InjectionToken } from '@angular/core';

/**
 * Clinic identity used by every layout and page. Pages never hard-code the clinic name or contact details.
 *
 * TEMPORARY: the values below are the provisional identity approved for Issue #7, not the clinic's real brand.
 * The real name, contact details and address are unknown and must come from the owner. Do not invent them.
 * To re-brand:
 *  - name and contact details: change DEFAULT_BRAND below
 *  - colours: change the brand primitives in src/styles/_tokens.scss
 *  - logo mark: replace the SVG in shared/ui/brand-mark/brand-mark.ts and public/favicon.svg
 */
export interface BrandConfig {
  /** Display name of the clinic. */
  readonly name: string;
  /** One-sentence description used in the footer. Describes the website, not unverified clinic facts. */
  readonly description: string;
  /** Telephone number in E.164 format (DEC-012), for example "+<country><number>". `null` until provided. */
  readonly phoneE164: string | null;
  /** Postal address as the clinic writes it. `null` until provided. */
  readonly address: string | null;
}

export const DEFAULT_BRAND: BrandConfig = {
  name: 'عيادة الأسنان',
  description: 'موقع العيادة للحجز الإلكتروني ومتابعة المواعيد.',
  phoneE164: null,
  address: null,
};

export const BRAND = new InjectionToken<BrandConfig>('BRAND', {
  providedIn: 'root',
  factory: () => DEFAULT_BRAND,
});

/** E.164: "+" followed by 8 to 15 digits, first digit not zero. */
const E164 = /^\+[1-9]\d{7,14}$/;

/** `tel:` URI for a configured phone number, or `null` when it is missing or not valid E.164. */
export function telUri(phoneE164: string | null): string | null {
  return phoneE164 && E164.test(phoneE164) ? `tel:${phoneE164}` : null;
}
