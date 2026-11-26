import { HttpErrorResponse } from '@angular/common/http';

export const BOOKING_SETTINGS_URL = '/api/admin/booking-settings';

export interface SettingRange {
  readonly min: number;
  readonly max: number;
}

/** GET /api/admin/booking-settings (MVP-012, DEC-024). The time zone is read-only. */
export interface BookingSettings {
  readonly timeZoneId: string;
  readonly slotIncrementMinutes: number;
  readonly minimumLeadTimeMinutes: number;
  readonly maximumDaysAhead: number;
  readonly version: number;
  readonly updatedAtUtc: string;
  /** Null for the owner-approved initial values (version 1). */
  readonly updatedByStaffId: string | null;
  /** Server bounds: the form validates with exactly these. */
  readonly limits: {
    readonly slotIncrementMinutes: SettingRange;
    readonly minimumLeadTimeMinutes: SettingRange;
    readonly maximumDaysAhead: SettingRange;
  };
}

/** PUT response. `changed` is false for an identical save (no new version). */
export interface BookingSettingsSaveResult {
  readonly changed: boolean;
  readonly settings: BookingSettings;
}

export type SettingField = 'slotIncrementMinutes' | 'minimumLeadTimeMinutes' | 'maximumDaysAhead';

export const SETTING_FIELDS: readonly SettingField[] = ['slotIncrementMinutes', 'minimumLeadTimeMinutes', 'maximumDaysAhead'];

export type LoadProblem = 'forbidden' | 'unavailable' | 'network';

/**
 * A failed save. `mustReload`: the outcome is unknown or another admin saved meanwhile, so the form must be refreshed
 * from the server before any new attempt (never a blind resubmit).
 */
export interface SaveProblem {
  readonly message: string;
  readonly mustReload: boolean;
  readonly fields: readonly string[];
}

const code = (error: HttpErrorResponse): unknown => (typeof error.error === 'object' && error.error ? (error.error as Record<string, unknown>)['code'] : undefined);

export function loadProblem(error: unknown): LoadProblem {
  if (!(error instanceof HttpErrorResponse) || error.status === 0) return 'network';
  return error.status === 403 ? 'forbidden' : 'unavailable';
}

export function saveProblem(error: unknown): SaveProblem {
  if (!(error instanceof HttpErrorResponse) || error.status === 0) {
    return {
      message: 'انقطع الاتصال قبل وصول الرد، فلا نعرف إن حُفظت التغييرات. أعد تحميل الإعدادات للتحقق من القيم المحفوظة قبل أي محاولة جديدة.',
      mustReload: true,
      fields: [],
    };
  }
  if (error.status === 412 || code(error) === 'admin.booking_settings_version_mismatch') {
    return {
      message: 'حفظ موظف آخر إعدادات الحجز بعد أن حمّلتها، ولم تُحفظ تغييراتك حتى لا تُستبدل تغييراته. أعد التحميل لمراجعة القيم الحالية، ثم أدخل تعديلك واحفظ من جديد.',
      mustReload: true,
      fields: [],
    };
  }
  if (error.status === 400 || error.status === 413) {
    const errors = (typeof error.error === 'object' && error.error ? (error.error as Record<string, unknown>)['errors'] : null) ?? {};
    return { message: 'رفض الخادم بعض القيم. صحّح الحقول المحددة ثم احفظ.', mustReload: false, fields: Object.keys(errors as object) };
  }
  if (error.status === 403) {
    return { message: 'ليس لهذا الحساب صلاحية تعديل إعدادات الحجز، أو انتهت صلاحية رمز الأمان. أعد تحميل الصفحة.', mustReload: true, fields: [] };
  }
  return {
    message: 'تعذّر حفظ إعدادات الحجز الآن، ولم نتأكد من النتيجة. أعد التحميل للتحقق من القيم المحفوظة ثم حاول مرة أخرى.',
    mustReload: true,
    fields: [],
  };
}

/** Whole number inside the server's range, or an Arabic error. */
export function validateSetting(value: string, range: SettingRange, unit: string): string | null {
  const trimmed = value.trim();
  if (!/^\d+$/.test(trimmed)) return `أدخل عددًا صحيحًا من ${range.min} إلى ${range.max} ${unit}.`;
  const number = Number(trimmed);
  return number < range.min || number > range.max ? `القيمة المسموح بها من ${range.min} إلى ${range.max} ${unit}.` : null;
}

const updatedFormat = (timeZone: string) =>
  new Intl.DateTimeFormat('ar-EG-u-nu-latn', { timeZone, dateStyle: 'long', timeStyle: 'short' });

/** Last-update instant in the clinic zone (never the browser's). */
export function formatUpdatedAt(settings: BookingSettings): string {
  try {
    return updatedFormat(settings.timeZoneId).format(new Date(settings.updatedAtUtc));
  } catch {
    return settings.updatedAtUtc;
  }
}
