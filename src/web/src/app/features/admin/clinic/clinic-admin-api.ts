import { HttpErrorResponse } from '@angular/common/http';
import { newOperationKey } from '../appointments/admin-appointments-api';

/** /api/admin/doctors item (staff only). */
export interface AdminDoctor {
  readonly id: string;
  readonly name: string;
  readonly isActive: boolean;
  readonly version: number;
  readonly serviceIds: readonly string[];
}

/** /api/admin/services item. Price is a plain amount: no currency is configured (owner decision). */
export interface AdminService {
  readonly id: string;
  readonly name: string;
  readonly durationMinutes: number;
  readonly bufferMinutes: number;
  readonly price: number | null;
  readonly isActive: boolean;
  readonly version: number;
  readonly doctorIds: readonly string[];
}

export interface ServiceUpdateResult {
  readonly service: AdminService;
  readonly upcomingAppointmentsWithOtherLength: number;
}

export interface WorkingHours {
  readonly id: string;
  readonly weekday: number;
  readonly start: string;
  readonly end: string;
  readonly version: number;
}

export interface Closure {
  readonly id: string;
  readonly date: string;
  readonly start: string | null;
  readonly end: string | null;
  readonly note: string | null;
  readonly version: number;
}

export interface DoctorSchedule {
  readonly doctor: AdminDoctor;
  readonly workingHours: readonly WorkingHours[];
  readonly closures: readonly Closure[];
}

export const CLINIC_ADMIN = '/api/admin';

/** Arabic weekday names, index = server weekday (0 = Sunday). */
export const WEEKDAYS = ['الأحد', 'الاثنين', 'الثلاثاء', 'الأربعاء', 'الخميس', 'الجمعة', 'السبت'] as const;

/**
 * One Idempotency-Key per create ATTEMPT: reused when the same submission is retried after a network error, replaced
 * as soon as the form changes or the server answered.
 */
export class AttemptKey {
  private key: string | null = null;

  get(): string {
    this.key ??= newOperationKey();
    return this.key;
  }

  reset(): void {
    this.key = null;
  }
}

/** Human message for a failed admin call, plus whether reloading is the fix (stale version). */
export function clinicError(error: unknown): { message: string; stale: boolean; references: string[] } {
  if (!(error instanceof HttpErrorResponse)) return { message: 'تعذّر الاتصال بالخادم. حاول مرة أخرى.', stale: false, references: [] };
  const body = (typeof error.error === 'object' && error.error) || {};
  const code = (body as Record<string, unknown>)['code'];
  const references = Array.isArray((body as Record<string, unknown>)['references'])
    ? ((body as Record<string, unknown>)['references'] as string[])
    : [];
  const count = (body as Record<string, unknown>)['affectedAppointments'];
  switch (code) {
    case 'clinic.version_mismatch':
      return { message: 'غيّر شخص آخر هذا العنصر بعد تحميله. أعد التحميل ثم حاول مجددًا.', stale: true, references };
    case 'clinic.change_affects_bookings':
      return {
        // The server lists references only for accounts that may read appointments (EDHR-002A).
        message: `هذا التغيير يُبطل ${typeof count === 'number' ? count : ''} موعدًا قادمًا. ${
          references.length
            ? 'ألغِ هذه المواعيد أو انقلها أولًا من صفحة المواعيد ثم أعد المحاولة.'
            : 'اطلب ممن لديه صلاحية المواعيد إلغاءها أو نقلها أولًا ثم أعد المحاولة.'
        }`,
        stale: false,
        references,
      };
    case 'clinic.working_hours_overlap':
      return { message: 'هذه الفترة تتداخل مع فترة عمل أخرى للطبيب في نفس اليوم.', stale: false, references };
    case 'clinic.closure_overlap':
      return { message: 'هذا الإغلاق يتداخل مع إغلاق آخر في نفس التاريخ.', stale: false, references };
    case 'clinic.invalid_request':
      return { message: 'تحقّق من الحقول المطلوبة وقيمها.', stale: false, references };
    case 'clinic.doctor_not_found':
    case 'clinic.service_not_found':
    case 'clinic.working_hours_not_found':
    case 'clinic.closure_not_found':
      return { message: 'لم يعد هذا العنصر موجودًا. أعد التحميل.', stale: true, references };
    default:
      return { message: 'تعذّر حفظ التغيير. حاول مرة أخرى بعد قليل.', stale: false, references };
  }
}

export const minutesLabel = (minutes: number) => `${minutes} ${minutes >= 3 && minutes <= 10 ? 'دقائق' : 'دقيقة'}`;
