import profile from '../../../../../../docs/CLINIC_PROFILE.md' with { loader: 'text' };
import indexHtml from '../../../index.html' with { loader: 'text' };
import { DEFAULT_BRAND, telUri } from './brand.config';
import { clockTime, weekdaysLabel } from './opening-hours';

/**
 * docs/CLINIC_PROFILE.md is canonical (DEC-025, DEC-028). The website's built-in identity must equal it byte for byte,
 * and index.html must repeat the same name and description.
 */
describe('clinic profile parity', () => {
  /** The "Value" cell of a row in the profile's identity table. */
  function field(label: string): string {
    const row = profile.split('\n').find((line) => line.startsWith(`| ${label} |`));
    expect(row, `profile row "${label}"`).toBeDefined();
    return row!.split('|')[2].trim();
  }

  it('uses the approved names, doctor and qualification', () => {
    expect(DEFAULT_BRAND.name).toBe(field('Clinic name (Arabic)'));
    expect(DEFAULT_BRAND.nameEn).toBe(field('Clinic name (English)'));
    expect(field('Doctor (booking catalog)').split(':')[0]).toBe(DEFAULT_BRAND.doctor.name);
    expect(DEFAULT_BRAND.doctor.qualification).toBe(field('Education'));
  });

  it('uses both approved phone numbers with their E.164 forms, as valid tel: links', () => {
    const { booking, emergency } = DEFAULT_BRAND.phones;
    expect(field('Booking and inquiries phone')).toBe(`${booking.number} (\`${booking.e164}\`)`);
    expect(field('Emergencies and contact phone').startsWith(`${emergency.number} (\`${emergency.e164}\`).`)).toBe(true);
    expect(telUri(booking.e164)).toBe(`tel:${booking.e164}`);
    expect(telUri(emergency.e164)).toBe(`tel:${emergency.e164}`);
    for (const phone of [booking, emergency]) expect(phone.e164).toBe(`+2${phone.number}`);
  });

  it('uses the approved address and map link', () => {
    expect(DEFAULT_BRAND.address).toBe(field('Address'));
    expect(DEFAULT_BRAND.mapUrl).toBe(field('Map'));
    expect(DEFAULT_BRAND.mapUrl.startsWith('https://')).toBe(true);
  });

  it('uses the approved normal week in the clinic time zone', () => {
    const days = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];
    const line = /\*\*Weekly hours:\*\* (\w+) to (\w+), (\d\d:\d\d)–(\d\d:\d\d) clinic-local time\. (\w+) and (\w+) are closed\./.exec(
      profile,
    );
    expect(line, 'weekly hours line').not.toBeNull();
    const [, first, last, from, to, closedA, closedB] = line!;
    const open = days.slice(days.indexOf(first), days.indexOf(last) + 1).map((d) => days.indexOf(d));

    expect(DEFAULT_BRAND.openingHours.week).toEqual([
      { weekdays: open, open: { from, to } },
      { weekdays: [days.indexOf(closedA), days.indexOf(closedB)], open: null },
    ]);
    expect(profile).toContain(`**Booking policy:** \`${DEFAULT_BRAND.openingHours.timeZone} / `);
  });

  it('is repeated by index.html (shown before the app starts), with no canonical URL, page URL or share image', () => {
    const { name, description } = DEFAULT_BRAND;

    expect(indexHtml).toContain('<html lang="ar" dir="rtl">');
    expect(indexHtml).toContain(`<title>${name}</title>`);
    expect(indexHtml).toContain(`<meta name="description" content="${description}">`);
    expect(indexHtml).toContain(`<meta property="og:site_name" content="${name}">`);
    expect(indexHtml).toContain(`<meta property="og:title" content="${name}">`);
    expect(indexHtml).toContain(`<meta property="og:description" content="${description}">`);
    expect(indexHtml).not.toMatch(/rel="canonical"|og:url|og:image|application\/ld\+json/);
  });
});

describe('opening hours wording', () => {
  it('names runs of days as a range and other days one by one', () => {
    expect(weekdaysLabel([0, 1, 2, 3, 4])).toBe('من الأحد إلى الخميس');
    expect(weekdaysLabel([5, 6])).toBe('الجمعة والسبت');
    expect(weekdaysLabel([1, 3, 5])).toBe('الاثنين والأربعاء والجمعة');
    expect(weekdaysLabel([2])).toBe('الثلاثاء');
  });

  it('writes clock times in 12-hour form with Latin digits', () => {
    expect(clockTime('16:00')).toEqual({ digits: '4:00', period: 'مساءً' });
    expect(clockTime('22:00')).toEqual({ digits: '10:00', period: 'مساءً' });
    expect(clockTime('09:30')).toEqual({ digits: '9:30', period: 'صباحًا' });
    expect(clockTime('00:15')).toEqual({ digits: '12:15', period: 'صباحًا' });
    expect(clockTime('12:00')).toEqual({ digits: '12:00', period: 'مساءً' });
  });
});
