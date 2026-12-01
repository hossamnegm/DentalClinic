import { HttpErrorResponse, HttpParams } from '@angular/common/http';
import type { AppointmentSubject } from '../patients/appointment-subject';

/** GET /api/admin/appointments item (staff only; never cached, never stored in the browser). */
export interface AdminAppointment {
  readonly id: string;
  readonly reference: string;
  readonly status: AppointmentStatus;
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
  /** Optimistic-concurrency version; send it back as expectedVersion with every command. */
  readonly version: number;
  /** The appointment's stored zone; startLocal/appointmentEndLocal are in it (receipts, history). */
  readonly timeZone: string;
  /**
   * Calendar projection in the CURRENTLY configured clinic zone (the page's timeZone), i.e. the date the server's
   * from/to filter used. Calendars group and display by these, so every returned item lands in exactly one column.
   */
  readonly calendarDate: string;
  readonly calendarStartLocal: string;
  readonly calendarEndLocal: string;
  /** MVP-010: online booking by the patient (OTP-verified phone) or created by staff in this portal. */
  readonly source: 'patient' | 'staff';
  readonly createdByStaffId: string | null;
}

export type AppointmentStatus = 'confirmed' | 'checked_in' | 'in_progress' | 'completed' | 'cancelled' | 'no_show';

export const STATUS_LABEL: Record<AppointmentStatus, string> = {
  confirmed: 'مؤكَّد',
  checked_in: 'حضر المريض',
  in_progress: 'قيد العلاج',
  completed: 'مكتمل',
  cancelled: 'ملغى',
  no_show: 'لم يحضر',
};

/**
 * Action names returned by the server in allowedActions (DEC-019). `no_show` (DEC-026) appears only once the server's
 * clock says start + 15 minutes has passed, and is never a one-click action in the UI (it needs a confirmation).
 */
export type AppointmentAction = 'checked_in' | 'in_progress' | 'completed' | 'no_show' | 'cancel' | 'reschedule';

/** V1 operational constant (DEC-026): a No-show may be recorded from 15 minutes after the scheduled start. */
export const NO_SHOW_GRACE_MINUTES = 15;

export const STATUS_ACTION_LABEL: Partial<Record<AppointmentAction, string>> = {
  checked_in: 'تسجيل الحضور',
  in_progress: 'بدء العلاج',
  completed: 'إنهاء الموعد',
};

export interface AppointmentHistoryEntry {
  readonly id: string;
  readonly action: 'status_changed' | 'cancelled' | 'rescheduled';
  readonly fromStatus: AppointmentStatus;
  readonly toStatus: AppointmentStatus;
  readonly fromStartLocal: string;
  readonly toStartLocal: string;
  readonly reason: string | null;
  /** Null when the patient acted (MVP-009 self-service cancellation). */
  readonly staffAccountId: string | null;
  readonly versionAfter: number;
  readonly occurredAtUtc: string;
  readonly actor: 'staff' | 'patient';
}

/** GET /api/admin/appointments/{reference} */
export interface AdminAppointmentDetail extends AdminAppointment {
  /** EDHR-002B: whom the visit is for (separate from the booking record in `patient`). */
  readonly subject?: AppointmentSubject;
  readonly history: readonly AppointmentHistoryEntry[];
  /** Evaluated with the server's clock when the detail was loaded; the server re-checks every command. */
  readonly allowedActions: readonly AppointmentAction[];
  /** Confirmed only: start + 15 min (UTC), when No-show becomes allowed. */
  readonly noShowAllowedFromUtc?: string | null;
  /** Staff-created only: 'regular' or 'immediate' (MVP-014). */
  readonly staffBookingMode?: 'regular' | 'immediate' | null;
  /** Admin-only reason of an immediate staff booking. */
  readonly immediateBookingReason?: string | null;
}

/** GET /api/admin/appointments/{reference}/reschedule-options?date= */
export interface RescheduleOptions {
  readonly reference: string;
  readonly version: number;
  readonly date: string;
  readonly timeZone: string;
  readonly bookingWindow: { readonly firstDate: string; readonly lastDate: string };
  readonly slots: readonly { readonly startAtUtc: string; readonly endAtUtc: string; readonly startLocal: string; readonly endLocal: string }[];
}

/** Stable command failure messages, keyed by the server's problem `code`. */
export const COMMAND_ERROR_TEXT: Record<string, string> = {
  'booking.appointment_version_mismatch': 'غيّر شخص آخر هذا الموعد بعد فتحه. أعد التحميل لرؤية حالته الحالية ثم حاول مجددًا.',
  'booking.invalid_state_transition': 'حالة الموعد الحالية لا تسمح بهذا الإجراء. أعد التحميل.',
  'booking.appointment_not_reschedulable': 'يمكن نقل المواعيد المؤكَّدة التي لم تبدأ فقط.',
  'booking.slot_unavailable': 'هذا الوقت لم يعد متاحًا. اختر وقتًا آخر من القائمة المحدَّثة.',
  'booking.slot_not_bookable': 'هذا الوقت غير متاح للحجز حاليًا. اختر وقتًا من القائمة.',
  'booking.service_duration_changed': 'تغيّرت مدة الخدمة منذ الحجز، لذلك لا يمكن نقل هذا الموعد دون تغيير مدة العلاج.',
  'booking.reschedule_unchanged': 'الوقت الجديد هو نفس الوقت الحالي.',
  'booking.idempotency_key_conflict': 'تعذّر تنفيذ الطلب. أعد المحاولة.',
  'booking.date_in_past': 'التاريخ المختار في الماضي.',
  'booking.date_beyond_booking_window': 'التاريخ المختار خارج نافذة الحجز.',
  'booking.no_show_grace_not_elapsed': 'لا يمكن تسجيل عدم الحضور قبل مرور 15 دقيقة على موعد البدء. حاول بعد قليل.',
};

export function newOperationKey(): string {
  return typeof crypto.randomUUID === 'function'
    ? crypto.randomUUID()
    : Array.from(crypto.getRandomValues(new Uint8Array(16)), (b) => b.toString(16).padStart(2, '0')).join('');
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

/** Groups appointments by their calendar date (configured clinic zone), keeping the server's order inside each day. */
export function groupByLocalDate(items: readonly AdminAppointment[]): Map<string, AdminAppointment[]> {
  const groups = new Map<string, AdminAppointment[]>();
  for (const item of items) {
    const day = item.calendarDate;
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
