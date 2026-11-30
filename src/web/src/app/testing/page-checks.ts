/** Shared assertions for page structure in tests. */

/** Heading levels in document order, e.g. [1, 2, 3, 2]. */
export function headingLevels(root: ParentNode): number[] {
  return [...root.querySelectorAll('h1, h2, h3, h4, h5, h6')].map((h) => Number(h.tagName.substring(1)));
}

/**
 * Exactly one h1, and no heading skips a level going down (h2 -> h4 is a skip; h3 -> h2 is fine).
 * Returns a description of the first problem, or null.
 */
export function headingOutlineProblem(root: ParentNode): string | null {
  const levels = headingLevels(root);
  const h1Count = levels.filter((l) => l === 1).length;
  if (h1Count !== 1) return `expected exactly one h1, found ${h1Count} (${levels.join(',')})`;
  for (let i = 1; i < levels.length; i++) {
    if (levels[i] > levels[i - 1] + 1) return `heading level skips from h${levels[i - 1]} to h${levels[i]}`;
  }
  return null;
}

/** Text that would look like invented clinic facts: prices, currencies, ratings or doctor titles. */
export const FABRICATED_FACT_PATTERN = /(ج\.م|جنيه|EGP|\$|€|ريال|درهم|★|تقييم|نجوم|دكتور|طبيب الأسنان)/;

/**
 * Claims the clinic never approved (docs/CLINIC_PROFILE.md): specialist or academic titles, experience, superiority,
 * guarantees or round-the-clock opening. "استشارة" (consultation) is a service and does not match.
 */
export const UNSUPPORTED_CLAIM_PATTERN =
  /(أخصائي|اخصائي|استشاري|أستاذ|بروفيسور|خبرة|الأفضل|أفضل|رائد|متميز|مضمون|ضمان|بدون ألم|24 ساعة|٢٤ ساعة|طوال اليوم)/;

/** "Round the clock" may appear only where the site says the emergency number is NOT such a service. */
export function claimsRoundTheClockService(text: string): boolean {
  const mentions = text.match(/على مدار الساعة/g)?.length ?? 0;
  const denials = text.match(/لا يعني رقم الطوارئ والتواصل توفّر خدمة على مدار الساعة/g)?.length ?? 0;
  return mentions > denials;
}
