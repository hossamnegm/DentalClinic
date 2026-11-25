import { HttpErrorResponse } from '@angular/common/http';

/** GET/POST /api/admin/calendar/blocks item (staff only; the reason is internal and never public). */
export interface CalendarBlock {
  readonly id: string;
  readonly doctor: { readonly id: string; readonly name: string | null };
  readonly status: 'active' | 'released';
  readonly startAtUtc: string;
  readonly endAtUtc: string;
  /** Currently configured clinic zone; the calendar* fields are in it. */
  readonly timeZone: string;
  readonly calendarDate: string;
  /** Clinic-local start/end with offset, e.g. "2030-01-06T23:00:00+02:00" (end is exclusive). */
  readonly calendarStartLocal: string;
  readonly calendarEndLocal: string;
  readonly reason: string;
  readonly createdByStaffId: string;
  readonly createdAtUtc: string;
  readonly releasedAtUtc: string | null;
  readonly releasedByStaffId: string | null;
  readonly version: number;
  readonly canRelease: boolean;
}

export interface CalendarBlockPage {
  readonly from: string;
  readonly to: string;
  readonly timeZone: string;
  readonly items: readonly CalendarBlock[];
  readonly truncated: boolean;
}

export const CALENDAR_BLOCKS_URL = '/api/admin/calendar/blocks';
export const BLOCK_REASON_MAX = 500;

/** Clinic-local date (yyyy-MM-dd) and HH:mm of a server local timestamp: no browser time-zone conversion. */
const datePart = (isoLocal: string) => isoLocal.slice(0, 10);
const timePart = (isoLocal: string) => isoLocal.slice(11, 16);

const previousDay = (date: string) => {
  const d = new Date(`${date}T00:00:00Z`);
  d.setUTCDate(d.getUTCDate() - 1);
  return d.toISOString().slice(0, 10);
};

/** Last clinic-local date the half-open block touches (an end at exactly 00:00 belongs to the previous day). */
export function lastBlockDate(block: CalendarBlock): string {
  const end = datePart(block.calendarEndLocal);
  return timePart(block.calendarEndLocal) === '00:00' && end > datePart(block.calendarStartLocal) ? previousDay(end) : end;
}

/** True when the block occupies part of the clinic-local date (cross-midnight blocks touch several days). */
export function blockTouches(block: CalendarBlock, date: string): boolean {
  return datePart(block.calendarStartLocal) <= date && date <= lastBlockDate(block);
}

/** "10:00–11:00", or with dates when the block spans more than one clinic day. */
export function blockTimeLabel(block: CalendarBlock, formatDay: (date: string) => string): string {
  const start = timePart(block.calendarStartLocal);
  const end = timePart(block.calendarEndLocal);
  const startDate = datePart(block.calendarStartLocal);
  const endDate = datePart(block.calendarEndLocal);
  return startDate === endDate ? `${start}–${end}` : `${formatDay(startDate)} ${start} – ${formatDay(endDate)} ${end}`;
}

const FIELD_TEXT: Record<string, string> = {
  doctorId: 'اختر الطبيب.',
  start: 'وقت البداية غير صالح بتوقيت العيادة (قد يكون ضمن تغيير التوقيت الصيفي).',
  end: 'وقت النهاية يجب أن يكون بعد البداية، وألا تتجاوز المدة 31 يومًا، وأن يكون صالحًا بتوقيت العيادة.',
  reason: `اكتب سببًا داخليًا في سطر واحد (حتى ${BLOCK_REASON_MAX} حرف).`,
};

/** Arabic message for a failed block call, plus whether reloading is the fix. */
export function blockError(error: unknown): { message: string; stale: boolean } {
  if (!(error instanceof HttpErrorResponse)) return { message: 'تعذّر الاتصال بالخادم. حاول مرة أخرى.', stale: false };
  const body = (typeof error.error === 'object' && error.error) || {};
  const code = (body as Record<string, unknown>)['code'];
  switch (code) {
    case 'booking.slot_unavailable':
      return { message: 'هذه الفترة تتداخل مع موعد محجوز (حتى لو كان مكتملًا) أو مع وقت محجوب آخر. اختر فترة أخرى.', stale: true };
    case 'booking.block_start_in_past':
      return { message: 'لا يمكن حجب وقت في الماضي. اختر بداية لاحقة.', stale: false };
    case 'booking.doctor_not_found':
      return { message: 'لم يعد هذا الطبيب موجودًا. أعد التحميل.', stale: true };
    case 'booking.block_version_mismatch':
      return { message: 'تغيّر هذا الوقت المحجوب بعد تحميله. أعد التحميل ثم حاول مجددًا.', stale: true };
    case 'booking.block_not_releasable':
      return { message: 'انتهى هذا الوقت المحجوب؛ أصبح سجلًا للعرض فقط.', stale: true };
    case 'booking.block_not_found':
      return { message: 'لم يعد هذا الوقت المحجوب موجودًا. أعد التحميل.', stale: true };
    case 'booking.invalid_block_request': {
      const errors = (body as Record<string, unknown>)['errors'];
      const fields = errors && typeof errors === 'object' ? Object.keys(errors) : [];
      const text = fields.map((f) => FIELD_TEXT[f]).filter((t): t is string => !!t);
      return { message: text.length ? text.join(' ') : 'تحقّق من الحقول المطلوبة وقيمها.', stale: false };
    }
    case 'admin.clinic_timezone_not_configured':
      return { message: 'لم يُضبط توقيت العيادة على الخادم بعد، لذلك لا يمكن حجب الوقت بأمان.', stale: false };
    default:
      return { message: 'تعذّر حفظ التغيير. حاول مرة أخرى بعد قليل.', stale: false };
  }
}
