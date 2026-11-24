import { HttpErrorResponse, HttpParams } from '@angular/common/http';

/** GET /api/admin/appointments item (staff only; never cached, never stored in the browser). */
export interface AdminAppointment {
  readonly id: string;
  readonly reference: string;
  readonly status: 'confirmed' | string;
  readonly startAtUtc: string;
  /** Clinic-local start with offset, e.g. "2030-01-06T10:00:00+02:00". */
  readonly startLocal: string;
  /** Start + treatment duration (patient-facing end; the cleanup buffer is NOT included). */
  readonly appointmentEndLocal: string;
  readonly durationMinutes: number;
  readonly bufferMinutes: number;
  /** End of the occupied calendar interval (duration + buffer), UTC. */
  readonly occupiedUntilUtc: string;
  readonly doctor: { readonly id: string; readonly name: string | null };
  readonly service: { readonly id: string; readonly name: string | null };
  readonly patient: { readonly id: string; readonly fullName: string | null; readonly phoneE164: string | null };
  readonly createdAtUtc: string;
}

export interface AdminAppointmentPage {
  /** Clinic-local inclusive range actually used by the server (yyyy-MM-dd). */
  readonly from: string;
  readonly to: string;
  readonly timeZone: string;
  readonly items: readonly AdminAppointment[];
  readonly nextCursor: string | null;
}

export interface AppointmentQuery {
  readonly from?: string;
  readonly to?: string;
  readonly doctorId?: string;
  readonly reference?: string;
  readonly cursor?: string;
  readonly limit?: number;
}

export const ADMIN_APPOINTMENTS_URL = '/api/admin/appointments';
export const MAX_RANGE_DAYS = 31;
export const PAGE_SIZE = 50;

/** Same format the server issues: DC-XXXXX-XXXXX (Crockford base32). */
export const REFERENCE_PATTERN = /^DC-[0-9A-HJKMNP-TV-Z]{5}-[0-9A-HJKMNP-TV-Z]{5}$/;

export function appointmentParams(query: AppointmentQuery): HttpParams {
  let params = new HttpParams();
  for (const [key, value] of Object.entries(query)) {
    if (value !== undefined && value !== null && value !== '') params = params.set(key, String(value));
  }
  return params;
}

export type AdminLoadError = 'timezone' | 'invalid' | 'forbidden' | 'network' | 'server';

export function adminLoadError(error: unknown): AdminLoadError {
  if (!(error instanceof HttpErrorResponse)) return 'network';
  const code = typeof error.error === 'object' && error.error !== null ? (error.error as Record<string, unknown>)['code'] : null;
  if (error.status === 503 && code === 'admin.clinic_timezone_not_configured') return 'timezone';
  if (error.status === 400) return 'invalid';
  if (error.status === 403) return 'forbidden';
  if (error.status === 0) return 'network';
  return 'server';
}

export const ADMIN_LOAD_ERROR_TEXT: Record<AdminLoadError, string> = {
  timezone: 'لم يُضبط توقيت العيادة على الخادم بعد، لذلك لا يمكن عرض المواعيد بأمان. يلزم ضبط الإعداد من قِبل المسؤول التقني.',
  invalid: 'تعذّر تنفيذ البحث بهذه القيم. تحقّق من التواريخ (31 يومًا كحد أقصى) ثم حاول مرة أخرى.',
  forbidden: 'ليست لديك صلاحية لعرض هذه البيانات.',
  network: 'تعذّر الاتصال بالخادم. تحقّق من الاتصال ثم أعد المحاولة.',
  server: 'حدث خطأ غير متوقع أثناء تحميل المواعيد. أعد المحاولة بعد قليل.',
};

/** yyyy-MM-dd of a clinic-local ISO timestamp (no browser time-zone conversion). */
export const localDate = (isoLocal: string) => isoLocal.slice(0, 10);

/** Groups appointments by clinic-local date, keeping the server's order inside each day. */
export function groupByLocalDate(items: readonly AdminAppointment[]): Map<string, AdminAppointment[]> {
  const groups = new Map<string, AdminAppointment[]>();
  for (const item of items) {
    const day = localDate(item.startLocal);
    const list = groups.get(day);
    if (list) list.push(item);
    else groups.set(day, [item]);
  }
  return groups;
}

/** Case-insensitive match on patient name, phone digits, reference, doctor or service name. */
export function matchesSearch(item: AdminAppointment, term: string): boolean {
  const needle = term.trim().toLowerCase();
  if (!needle) return true;
  const digits = needle.replace(/[^\d]/g, '');
  const haystack = [item.reference, item.patient.fullName, item.doctor.name, item.service.name]
    .filter((v): v is string => !!v)
    .map((v) => v.toLowerCase());
  if (haystack.some((v) => v.includes(needle))) return true;
  return digits.length >= 3 && (item.patient.phoneE164 ?? '').replace(/[^\d]/g, '').includes(digits);
}
