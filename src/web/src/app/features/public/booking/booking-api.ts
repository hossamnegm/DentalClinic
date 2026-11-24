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
  if (!(error instanceof HttpErrorResponse)) return { status: 0, code: null, bookingWindow: null };
  const body = (typeof error.error === 'object' && error.error !== null ? error.error : {}) as Record<string, unknown>;
  const window = body['bookingWindow'] as BookingWindow | undefined;
  return {
    status: error.status,
    code: typeof body['code'] === 'string' ? body['code'] : null,
    bookingWindow: window && typeof window.firstDate === 'string' && typeof window.lastDate === 'string' ? window : null,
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
