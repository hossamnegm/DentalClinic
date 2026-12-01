import { HttpErrorResponse } from '@angular/common/http';
import { AppointmentStatus } from './admin-appointments-api';

export const STAFF_BOOKING_URL = '/api/admin/appointments';
/** MVP-014 staff-only preview for the immediate mode (today, starts strictly after the server's now). */
export const IMMEDIATE_SLOTS_URL = '/api/admin/appointments/immediate-slots';
export const IMMEDIATE_REASON_MAX = 500;

export type StaffBookingMode = 'regular' | 'immediate';

/** GET /api/admin/appointments/immediate-slots?doctorId=&serviceId= */
export interface ImmediateSlotsResponse {
  readonly doctorId: string;
  readonly serviceId: string;
  /** Clinic-local today. */
  readonly date: string;
  readonly timeZone: string;
  readonly serverNowUtc: string;
  readonly slots: readonly { readonly startAtUtc: string; readonly endAtUtc: string; readonly startLocal: string; readonly endLocal: string }[];
}
export const PATIENT_NAME_MIN = 2;
export const PATIENT_NAME_MAX = 100;

/**
 * POST /api/admin/appointments receipt (201 first commit, 200 + Idempotent-Replayed for an exact retry). The patient
 * name and phone are the STORED values: for a reused patient that is the existing name, not the typed one. Admin only;
 * kept in component memory, never in browser storage.
 */
export interface StaffBookingReceipt {
  readonly reference: string;
  /** The appointment's CURRENT status (a replay can return a booking that changed since it was created). */
  readonly status: AppointmentStatus;
  readonly version: number;
  readonly doctor: { readonly id: string; readonly name: string | null };
  readonly service: { readonly id: string; readonly name: string | null };
  readonly patient: { readonly id: string; readonly fullName: string | null; readonly phoneE164: string | null; readonly recordNumber?: string | null };
  readonly patientRegistration: 'created' | 'reused';
  /** False: a reused patient's stored name differs from the typed one, which was NOT saved. */
  readonly enteredNameMatches: boolean;
  readonly startAtUtc: string;
  readonly occupiedUntilUtc: string;
  readonly startLocal: string;
  readonly appointmentEndLocal: string;
  readonly durationMinutes: number;
  readonly timeZone: string;
  /** Clinic-local date in the configured zone: the admin calendar day that shows this booking. */
  readonly calendarDate: string;
  readonly source: 'staff';
  readonly createdByStaffId: string;
  readonly createdAtUtc: string;
  /** MVP-014: 'immediate' when booked inside the lead time with a reason (the reason itself is not in the receipt). */
  readonly bookingMode: StaffBookingMode;
  /** EDHR-002B: whether the entered phone can manage this booking online. */
  readonly onlineSelfService?: boolean;
}

/** EDHR-002B: how the patient record is chosen. 'auto' is the earlier behaviour (by phone). */
export type PatientChoice = 'auto' | 'selected' | 'new';

const PATIENT_REFUSALS: Record<string, string> = {
  'patients.selection_required': 'أكثر من سجل يستخدم هذا الرقم. ابحث عن السجلات واختر السجل المقصود.',
  'patients.not_found': 'السجل المختار غير موجود. ابحث مرة أخرى.',
  'patients.duplicate_acknowledgement_required': 'توجد سجلات على هذا الرقم. أكّد أنك تحتاج سجلًا جديدًا منفصلًا.',
  'patients.phone_sharing_not_enabled': 'الرقم مرتبط بسجل آخر، ومشاركة رقم بين سجلين غير مفعّلة. لم يُسجَّل أي حجز.',
  'patients.record_quarantined': 'لا يمكن منح هذا الرقم صلاحية على سجل معزول. لم يُسجَّل أي حجز.',
  'auth.forbidden': 'لا تملك صلاحية هذا الخيار. لم يُسجَّل أي حجز.',
};

export type SubmitErrorKind = 'slot' | 'catalog' | 'invalid' | 'unconfigured' | 'retry' | 'session';

/** Arabic message for a failed booking call, what the form should do about it, and whether the same key may be reused. */
export function staffBookingError(error: unknown): { message: string; kind: SubmitErrorKind; fields: string[] } {
  if (!(error instanceof HttpErrorResponse) || error.status === 0) {
    return { message: 'تعذّر الاتصال بالخادم ولم نتأكد من تسجيل الحجز. أعد المحاولة: لن يُسجَّل الحجز مرتين.', kind: 'retry', fields: [] };
  }

  const body = (typeof error.error === 'object' && error.error) || {};
  const code = (body as Record<string, unknown>)['code'];
  // A refusal wrote nothing: a corrected request is a new attempt.
  if (typeof code === 'string' && PATIENT_REFUSALS[code]) {
    return { message: PATIENT_REFUSALS[code], kind: 'invalid', fields: [] };
  }

  switch (code) {
    case 'booking.slot_unavailable':
      return { message: 'حُجز هذا الوقت للتو أو حُجب. اختر وقتًا آخر من القائمة المحدّثة.', kind: 'slot', fields: [] };
    case 'booking.slot_not_bookable':
    case 'booking.immediate_booking_same_day_only':
    case 'booking.date_in_past':
    case 'booking.date_beyond_booking_window':
      return { message: 'لم يعد هذا الوقت متاحًا للحجز (تغيّرت المواعيد أو الإعدادات). اختر وقتًا من القائمة المحدّثة.', kind: 'slot', fields: [] };
    case 'booking.doctor_not_found':
    case 'booking.service_not_found':
    case 'booking.service_not_offered_by_doctor':
      return { message: 'لم يعد هذا الطبيب أو هذه الخدمة متاحَين للحجز. اختر من القائمة المحدّثة.', kind: 'catalog', fields: [] };
    case 'booking.invalid_staff_booking_request': {
      const errors = (body as Record<string, unknown>)['errors'];
      const fields = errors && typeof errors === 'object' ? Object.keys(errors) : [];
      return { message: 'راجع الحقول المطلوبة.', kind: 'invalid', fields };
    }
    case 'booking.idempotency_key_conflict':
      return { message: 'تعذّر تنفيذ الطلب. أعد المحاولة.', kind: 'invalid', fields: [] };
    case 'booking.availability_not_configured':
      return { message: 'لم تُضبط إعدادات مواعيد العيادة على الخادم بعد، لذلك لا يمكن الحجز بأمان.', kind: 'unconfigured', fields: [] };
    case 'auth.unauthenticated':
    case 'auth.csrf_token_invalid':
    case 'auth.csrf_origin_rejected':
      return { message: 'انتهت الجلسة أو رُفض الطلب لأسباب أمنية. سجّل الدخول مجددًا ثم أعد المحاولة. لم يُسجَّل أي حجز.', kind: 'session', fields: [] };
    default:
      // 5xx / temporary conflict: the outcome is unknown; retrying with the same key is safe.
      return { message: 'تعذّر إتمام الحجز ولم نتأكد من تسجيله. أعد المحاولة: لن يُسجَّل الحجز مرتين.', kind: 'retry', fields: [] };
  }
}
