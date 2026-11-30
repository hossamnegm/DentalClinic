import { InjectionToken } from '@angular/core';

/**
 * Clinic identity used by every layout and page. Pages never hard-code the clinic name or contact details.
 *
 * DEFAULT_BRAND is the owner-approved profile in docs/CLINIC_PROFILE.md, which is canonical: change the document first,
 * then this file (clinic-profile.spec.ts keeps them identical, index.html included). Only identity and contact facts
 * belong here. Services, doctors offering them and bookable times come from the Clinic database through the public API.
 *
 * Still provisional and awaiting approval: the logo mark (shared/ui/brand-mark and public/favicon.svg) and the colour
 * palette (src/styles/_tokens.scss). Neither is the clinic's final brand.
 */
export interface BrandConfig {
  /** Arabic clinic name: header, footer, logo, document titles and social metadata. */
  readonly name: string;
  /** English name, an optional transliteration; the public interface is Arabic-first. */
  readonly nameEn: string;
  /** One factual sentence: footer text and the fallback page description. */
  readonly description: string;
  /** The approved doctor introduction. No other title, specialty or experience claim is approved. */
  readonly doctor: {
    readonly name: string;
    readonly qualification: string;
  };
  readonly phones: {
    /** Booking and inquiries. */
    readonly booking: ClinicPhone;
    /** Emergencies and contact. Never presented as a 24-hour service. */
    readonly emergency: ClinicPhone;
  };
  /** Postal address exactly as the clinic writes it. */
  readonly address: string;
  /** External map link. The site embeds no map and states no coordinates. */
  readonly mapUrl: string;
  /** The approved normal week. Whether a time can be booked is decided by the server, never by this. */
  readonly openingHours: OpeningHours;
}

export interface ClinicPhone {
  /** As the clinic writes it; shown left-to-right with Latin digits (DEC-012). */
  readonly number: string;
  /** E.164, used for the `tel:` link. */
  readonly e164: string;
}

export interface OpeningHours {
  /** IANA zone of the times below. */
  readonly timeZone: string;
  /** How patients read that zone. */
  readonly timeZoneLabel: string;
  readonly week: readonly OpeningHoursRow[];
}

export interface OpeningHoursRow {
  /** Same numbering as the clinic database: 0 = Sunday … 6 = Saturday. */
  readonly weekdays: readonly number[];
  /** Clinic-local "HH:mm" range, or `null` when closed. */
  readonly open: { readonly from: string; readonly to: string } | null;
}

export const DEFAULT_BRAND: BrandConfig = {
  name: 'عيادة د/ أحمد هاشم للأسنان',
  nameEn: 'Ahmed Hashem Dental Clinic',
  description: 'عيادة أسنان في مركز منوف، محافظة المنوفية',
  doctor: {
    name: 'د. أحمد هاشم',
    qualification: 'حاصل على بكالوريوس طب وجراحة الفم والأسنان من جامعة طنطا',
  },
  phones: {
    booking: { number: '01016033698', e164: '+201016033698' },
    emergency: { number: '01025937307', e164: '+201025937307' },
  },
  address: 'مدخل فيشا الكبرى، الشارع الكبير، بجوار البريد، فوق محل سفنكس، مركز منوف، محافظة المنوفية، مصر',
  mapUrl: 'https://maps.app.goo.gl/Dkr94qJhJzeNHVop9',
  openingHours: {
    timeZone: 'Africa/Cairo',
    timeZoneLabel: 'بتوقيت القاهرة',
    week: [
      { weekdays: [0, 1, 2, 3, 4], open: { from: '16:00', to: '22:00' } },
      { weekdays: [5, 6], open: null },
    ],
  },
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
