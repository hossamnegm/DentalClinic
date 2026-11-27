import { HttpErrorResponse } from '@angular/common/http';

/**
 * GET /api/admin/reports/appointments (MVP-015, DEC-027): exact counts of the appointments whose CURRENT scheduled
 * clinic-local date is in [from, to] (inclusive), by CURRENT status. total = the six status counts added up.
 * No patient data. Kept in component memory only, never in browser storage.
 */
export interface AppointmentReport {
  /** yyyy-MM-dd, clinic-local (the server's today when the request had no dates). */
  readonly from: string;
  readonly to: string;
  readonly timeZone: string;
  readonly total: number;
  readonly confirmed: number;
  readonly checkedIn: number;
  readonly inProgress: number;
  readonly completed: number;
  readonly cancelled: number;
  readonly noShow: number;
}

export const APPOINTMENT_REPORT_URL = '/api/admin/reports/appointments';

/** Technical limit of the server (inclusive days). */
export const REPORT_MAX_DAYS = 366;

export type ReportError = 'invalid' | 'forbidden' | 'timezone' | 'network' | 'server';

export function reportError(error: unknown): ReportError {
  if (!(error instanceof HttpErrorResponse) || error.status === 0) return 'network';
  const code = typeof error.error === 'object' && error.error !== null ? (error.error as Record<string, unknown>)['code'] : null;
  if (error.status === 400) return 'invalid';
  if (error.status === 403) return 'forbidden';
  if (error.status === 503 && code === 'admin.clinic_timezone_not_configured') return 'timezone';
  return 'server';
}

export const REPORT_ERROR_TEXT: Record<ReportError, string> = {
  invalid: 'تعذّر إعداد التقرير بهذه التواريخ. اختر تاريخين صحيحين (البداية قبل النهاية، 366 يومًا كحد أقصى).',
  forbidden: 'ليست لديك صلاحية لعرض التقارير.',
  timezone: 'لم يُضبط توقيت العيادة على الخادم بعد، لذلك لا يمكن حساب التقرير بأمان.',
  network: 'تعذّر الاتصال بالخادم. تحقّق من الاتصال ثم أعد المحاولة.',
  server: 'حدث خطأ غير متوقع أثناء إعداد التقرير. أعد المحاولة بعد قليل.',
};

const DATE = /^\d{4}-\d{2}-\d{2}$/;

/** Day number of a yyyy-MM-dd string, or null when it is not a real calendar date. */
export function dayNumber(value: string): number | null {
  if (!DATE.test(value)) return null;
  const [y, m, d] = value.split('-').map(Number);
  const ms = Date.UTC(y, m - 1, d);
  const back = new Date(ms);
  return back.getUTCFullYear() === y && back.getUTCMonth() === m - 1 && back.getUTCDate() === d ? Math.floor(ms / 86_400_000) : null;
}

/** Client-side check of a range before asking the server (which re-validates). Null when the range is acceptable. */
export function rangeProblem(from: string, to: string): string | null {
  const start = dayNumber(from);
  const end = dayNumber(to);
  if (start === null || end === null) return 'اختر تاريخي البداية والنهاية.';
  if (end < start) return 'تاريخ النهاية يجب أن يكون في يوم البداية أو بعده.';
  if (end - start + 1 > REPORT_MAX_DAYS) return `الفترة يمكن أن تشمل ${REPORT_MAX_DAYS} يومًا كحد أقصى.`;
  return null;
}
