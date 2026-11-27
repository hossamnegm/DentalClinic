/** POST /api/otp/verify-management (200). A bearer secret for ONE booking reference: component memory only. */
export interface ManagementVerifyResponse {
  readonly managementToken: string;
  readonly expiresAtUtc: string;
}

/** POST /api/manage-booking/lookup (200): only the verified booking; no name, phone or internal ids. */
export interface ManagedBooking {
  readonly reference: string;
  readonly status: 'confirmed' | 'checked_in' | 'in_progress' | 'completed' | 'cancelled' | 'no_show';
  readonly version: number;
  readonly doctorName: string | null;
  readonly serviceName: string | null;
  readonly startAtUtc: string;
  /** Clinic-local ISO 8601 with offset, e.g. "2030-01-06T10:00:00+02:00". */
  readonly startLocal: string;
  readonly appointmentEndLocal: string;
  readonly durationMinutes: number;
  readonly timeZone: string;
  /** Decided by the server clock (DEC-022); the page never computes it from the browser clock. */
  readonly canCancel: boolean;
  readonly cancelBlockedReason: 'cancelled' | 'status' | 'notice' | null;
  readonly cancellationDeadlineLocal: string;
  readonly minimumNoticeHours: number;
}

/** POST /api/manage-booking/cancel (200, also on exact replay). */
export interface PatientCancellationResult {
  readonly reference: string;
  readonly status: string;
  readonly version: number;
  readonly startAtUtc: string;
  readonly startLocal: string;
  readonly appointmentEndLocal: string;
  readonly timeZone: string;
  readonly cancelledAtUtc: string;
}

/** Same format as the server (Crockford base32 without I, L, O, U). */
export const REFERENCE_PATTERN = /^DC-[0-9A-HJKMNP-TV-Z]{5}-[0-9A-HJKMNP-TV-Z]{5}$/;

/** Upper-cases, drops spaces and restores the dashes people often omit ("dc7kq2mx9d4p" → "DC-7KQ2M-X9D4P"). */
export function normalizeReference(input: string): string {
  const compact = input.toUpperCase().replace(/[\s_]/g, '');
  const parts = /^DC-?([0-9A-Z]{5})-?([0-9A-Z]{5})$/.exec(compact);
  return parts ? `DC-${parts[1]}-${parts[2]}` : compact;
}

export const STATUS_LABEL: Record<ManagedBooking['status'], string> = {
  confirmed: 'مؤكد',
  checked_in: 'تم تسجيل الحضور',
  in_progress: 'قيد العلاج',
  completed: 'مكتمل',
  cancelled: 'ملغى',
  no_show: 'لم يحضر',
};
