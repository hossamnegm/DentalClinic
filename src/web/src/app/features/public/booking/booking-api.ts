import { HttpErrorResponse } from '@angular/common/http';
import { InjectionToken } from '@angular/core';

/** GET /api/services item (public catalog; buffer and price are never exposed). */
export interface PublicService {
  readonly id: string;
  readonly name: string;
  readonly durationMinutes: number;
  readonly doctorIds: readonly string[];
}

/** GET /api/doctors item. */
export interface PublicDoctor {
  readonly id: string;
  readonly name: string;
}

export interface ItemsResponse<T> {
  readonly items: readonly T[];
}

/** Clinic-local first/last date that the API currently accepts (yyyy-MM-dd). */
export interface BookingWindow {
  readonly firstDate: string;
  readonly lastDate: string;
}

/** One bookable start. Local values are ISO 8601 with the clinic offset, e.g. "2030-01-06T10:00:00+02:00". */
export interface AvailabilitySlot {
  readonly startAtUtc: string;
  readonly endAtUtc: string;
  readonly startLocal: string;
  readonly endLocal: string;
}

/** GET /api/availability?doctorId=&serviceId=&date= */
export interface AvailabilityResponse {
  readonly doctorId: string;
  readonly serviceId: string;
  readonly date: string;
  readonly timeZone: string;
  readonly bookingWindow: BookingWindow;
  readonly slots: readonly AvailabilitySlot[];
}

/** The parts of an RFC 9457 problem response the UI uses. Clients branch on `code` (DEC-013). */
export interface ApiProblem {
  readonly status: number;
  readonly code: string | null;
  readonly bookingWindow: BookingWindow | null;
  readonly attemptsRemaining: number | null;
  readonly retryAfterSeconds: number | null;
}

/** GET /api/booking/capabilities */
export interface BookingCapabilities {
  readonly onlineBooking: boolean;
  /** MVP-009: patients may look up and cancel one verified booking online. */
  readonly manageBooking: boolean;
}

/** POST /api/otp/send (202) */
export interface OtpSendResponse {
  readonly challengeId: string;
  readonly expiresAtUtc: string;
  readonly resendAfterSeconds: number;
  readonly codeLength: number;
}

/** POST /api/otp/verify (200). The token is a bearer secret: memory only, never storage or URLs. */
export interface OtpVerifyResponse {
  readonly verificationToken: string;
  readonly expiresAtUtc: string;
}

/** POST /api/appointments (201 first commit, 200 exact replay). Shown only after the server committed it. */
export interface AppointmentReceipt {
  readonly reference: string;
  readonly status: string;
  readonly doctorId: string;
  readonly serviceId: string;
  readonly startAtUtc: string;
  readonly endAtUtc: string;
  readonly startLocal: string;
  readonly appointmentEndLocal: string;
  readonly durationMinutes: number;
  readonly timeZone: string;
}

export const AvailabilityErrorCodes = {
  notConfigured: 'booking.availability_not_configured',
  dateInPast: 'booking.date_in_past',
  dateBeyondWindow: 'booking.date_beyond_booking_window',
  doctorNotFound: 'booking.doctor_not_found',
  serviceNotFound: 'booking.service_not_found',
  serviceNotOffered: 'booking.service_not_offered_by_doctor',
} as const;

/** Reads status, `code` and `bookingWindow` from an HTTP error; network failures have status 0 and no code. */
export function problemOf(error: unknown): ApiProblem | null {
  if (!error) return null;
  const empty = { code: null, bookingWindow: null, attemptsRemaining: null, retryAfterSeconds: null };
  if (!(error instanceof HttpErrorResponse)) return { status: 0, ...empty };
  const body = (typeof error.error === 'object' && error.error !== null ? error.error : {}) as Record<string, unknown>;
  const window = body['bookingWindow'] as BookingWindow | undefined;
  const number = (key: string) => (typeof body[key] === 'number' ? (body[key] as number) : null);
  return {
    status: error.status,
    code: typeof body['code'] === 'string' ? body['code'] : null,
    bookingWindow: window && typeof window.firstDate === 'string' && typeof window.lastDate === 'string' ? window : null,
    attemptsRemaining: number('attemptsRemaining'),
    retryAfterSeconds: number('retryAfterSeconds'),
  };
}

/**
 * Today's date as yyyy-MM-dd, used only for the very first availability request. The server answers with the
 * clinic-local booking window, which then drives the date picker (the browser time zone is never trusted).
 */
export const BOOKING_TODAY = new InjectionToken<() => string>('BOOKING_TODAY', {
  providedIn: 'root',
  factory: () => () => toIsoDate(new Date()),
});

export function toIsoDate(date: Date): string {
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`;
}

/** Calendar arithmetic on yyyy-MM-dd strings, done in UTC so no local time zone can shift the day. */
export function addDays(isoDate: string, days: number): string {
  const [y, m, d] = isoDate.split('-').map(Number);
  return new Date(Date.UTC(y, m - 1, d + days)).toISOString().slice(0, 10);
}

/** Inclusive list of dates from `first` to `last`. Bounded by the API window (at most 91 days). */
export function dateRange(first: string, last: string): string[] {
  const days: string[] = [];
  for (let day = first; day <= last && days.length < 92; day = addDays(day, 1)) days.push(day);
  return days;
}

const utcDate = (isoDate: string) => {
  const [y, m, d] = isoDate.split('-').map(Number);
  return new Date(Date.UTC(y, m - 1, d));
};

// Arabic text with Latin digits (DEC-012). Formatting in UTC keeps the calendar date exactly as given.
const weekdayShort = new Intl.DateTimeFormat('ar-EG-u-nu-latn', { weekday: 'short', timeZone: 'UTC' });
const dayMonth = new Intl.DateTimeFormat('ar-EG-u-nu-latn', { day: 'numeric', month: 'short', timeZone: 'UTC' });
const longDate = new Intl.DateTimeFormat('ar-EG-u-nu-latn', {
  weekday: 'long',
  day: 'numeric',
  month: 'long',
  year: 'numeric',
  timeZone: 'UTC',
});

export const formatWeekday = (isoDate: string) => weekdayShort.format(utcDate(isoDate));
export const formatDayMonth = (isoDate: string) => dayMonth.format(utcDate(isoDate));
export const formatLongDate = (isoDate: string) => longDate.format(utcDate(isoDate));

/** "HH:mm" of a clinic-local ISO timestamp, Latin digits, no conversion through the browser time zone. */
export const localTime = (isoLocal: string) => isoLocal.slice(11, 16);

/** "30 دقيقة" / "5 دقائق" with Latin digits. */
export function formatMinutes(minutes: number): string {
  return `${minutes} ${minutes >= 3 && minutes <= 10 ? 'دقائق' : 'دقيقة'}`;
}

/** Same rule as the server (DEC-012): "+", country code, 8–15 digits in total, Latin digits only. */
export const E164_PATTERN = /^\+[1-9]\d{7,14}$/;

/** Removes spaces, dashes, dots and brackets people type in phone numbers; keeps the leading "+". */
export function normalizePhone(input: string): string {
  return input.replace(/[\s\-().]/g, '');
}

/** A fresh Idempotency-Key (UUID). One per booking attempt; reused only to retry that same attempt. */
export function newIdempotencyKey(): string {
  if (typeof crypto.randomUUID === 'function') return crypto.randomUUID();
  const bytes = crypto.getRandomValues(new Uint8Array(16));
  return Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
}
