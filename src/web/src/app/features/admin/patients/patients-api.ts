import { HttpErrorResponse } from '@angular/common/http';

export const PATIENTS_URL = '/api/admin/patients';
export const PATIENT_LOOKUP_URL = '/api/admin/patients/lookup';
export const REVIEW_CASES_URL = '/api/admin/patients/review-cases';

export type IdentityStatus = 'unverified' | 'provisional' | 'quarantined' | 'verified';

/** Minimum nonclinical record fields. `ageYears` is null until a date of birth can be recorded: never guessed. */
export interface PatientRecord {
  readonly id: string;
  readonly recordNumber: string;
  readonly fullName: string;
  readonly identityStatus: IdentityStatus;
  readonly ageYears: number | null;
  readonly version: number;
}

export interface PatientLookupResponse {
  readonly items: readonly { readonly patient: PatientRecord; readonly onlineSelfService: boolean }[];
  readonly truncated: boolean;
  readonly phoneSharingEnabled: boolean;
}

export interface PatientDetail {
  readonly patient: PatientRecord;
  readonly phones: readonly {
    readonly phone: string;
    readonly isContact: boolean;
    readonly isPrimaryContact: boolean;
    readonly onlineSelfService: boolean;
  }[];
}

export interface ReviewCase {
  readonly id: string;
  readonly kind: 'provisional_booking' | 'name_mismatch' | 'legacy_ambiguous' | 'phone_threshold' | 'quarantine' | 'verification_mismatch';
  readonly signal: string;
  readonly status: 'open' | 'resolved';
  readonly patient: PatientRecord;
  readonly phone: string | null;
  readonly declaredName: string | null;
  readonly note: string | null;
  readonly occurrences: number;
  readonly openedAtUtc: string;
  readonly version: number;
}

export interface ReviewCasePage {
  readonly items: readonly ReviewCase[];
  readonly nextCursor: string | null;
}

export const IDENTITY_STATUS_LABEL: Record<IdentityStatus, string> = {
  unverified: 'لم يتم تأكيد بيانات المريض',
  verified: 'تم تأكيد بيانات المريض',
  provisional: 'ملف مؤقت',
  quarantined: 'ملف معزول للمراجعة',
};

export const REVIEW_KIND_LABEL: Record<ReviewCase['kind'], string> = {
  provisional_booking: 'سجل مؤقت جديد',
  name_mismatch: 'اسم مختلف على نفس الرقم',
  legacy_ambiguous: 'سجل قديم قد يخلط أشخاصًا',
  phone_threshold: 'تنبيه: سجلات مؤقتة كثيرة على رقم واحد',
  quarantine: 'سجل معزول',
  verification_mismatch: 'عدم تطابق بيانات المريض',
};

/** The queue title of a case: the signal where the kind alone would mislead, otherwise the kind. */
export function reviewTitle(item: ReviewCase): string {
  if (item.signal === 'contact_only_record') return 'حجز أنشأ سجلًا جديدًا لرقم مسجّل كجهة اتصال في سجل آخر';
  // EDHR-002C: no booking is filed under a merged record.
  if (item.signal === 'merged_record' || item.signal === 'merged_only') return 'محاولة حجز عبر الإنترنت برقم سجل مدموج';
  return REVIEW_KIND_LABEL[item.kind];
}

export function ageText(record: PatientRecord): string {
  return record.ageYears === null ? 'العمر غير معروف' : `العمر ${record.ageYears}`;
}

const PROBLEM_TEXT: Record<string, string> = {
  'patients.verification_disabled': 'تأكيد بيانات المريض غير مفعّل.',
  'patients.identity_fields_incomplete': 'استكمل الجنس وتاريخ ميلاد دقيق من تعديل البيانات، ثم أعد التأكيد.',
  'patients.identity_values_changed': 'تغيّرت بيانات السجل. أعد تحميله وراجع البيانات مع المريض من جديد.',
  'patients.identity_already_verified': 'بيانات المريض مؤكدة بالفعل. استخدم التصحيح أو إلغاء التأكيد.',
  'patients.identity_not_verified': 'بيانات المريض غير مؤكدة. أعد تحميل السجل.',
  'patients.identity_field_locked': 'تُعدّل البيانات المؤكدة من إجراء تصحيح بيانات مؤكَّدة فقط.',
  'patients.identity_attest_required': 'هذا الإجراء متاح للطبيب أو مدير العيادة فقط.',
  'patients.identity_mismatch_open': 'يوجد عدم تطابق قيد المراجعة. عالج الحالة من قائمة المراجعة أولًا.',
  'patients.idempotency_conflict': 'تغيّر الطلب بعد إرساله. أعد فتح الإجراء وراجع البيانات.',
  'patients.merge_identity_conflict': 'بيانات السجلين المؤكدة مختلفة. راجع التأكيد قبل الدمج.',
  'patients.record_archived': 'السجل مؤرشف. أعد تنشيطه قبل تأكيد البيانات.',
  'patients.version_mismatch': 'تغيّر السجل منذ تحميله. أعد تحميله وراجع البيانات ثم أعد المحاولة.',
  'patients.name_unchanged': 'الاسم المُدخل هو الاسم الحالي.',
  'patients.already_quarantined': 'السجل معزول بالفعل.',
  'patients.record_quarantined': 'لا يمكن منح رقم جديد لسجل معزول.',
  'patients.grant_decision_required':
    'يوجد رقم آخر يدير حجوزات هذا السجل. اكتبه في خانة الرقم المراد استبداله لإلغائه، أو اختر إبقاءه مع كتابة السبب.',
  'patients.phone_sharing_not_enabled': 'الرقم مرتبط بسجل آخر، ومشاركة رقم بين سجلين غير مفعّلة.',
  'patients.channel_not_found': 'هذا الرقم غير مرتبط بالسجل.',
  'patients.not_found': 'السجل غير موجود.',
  'patients.review_case_resolved': 'أُغلقت هذه الحالة من قبل.',
  'patients.invalid_request': 'راجع الحقول المطلوبة.',
  'booking.subject_changed': 'تغيّر المريض الفعلي للزيارة. حدّث الموعد ثم أعد المحاولة.',
  'booking.subject_unchanged': 'هذا السجل هو المسجّل بالفعل.',
  'booking.subject_reason_required': 'اكتب سببًا إداريًا لأن الزيارة لسجل غير سجل الحجز.',
  'booking.subject_not_assignable': 'لا يمكن تسجيل المريض الفعلي إلا والموعد مؤكّد أو بعد تسجيل الحضور.',
  'booking.subject_record_unavailable': 'لا يمكن استخدام هذا السجل (غير موجود أو معزول).',
  // EDHR-002C
  'patients.record_merged': 'دُمج هذا السجل في سجل آخر؛ لا يُضاف إليه شيء. افتح السجل الحالي.',
  'patients.duplicate_candidates': 'توجد سجلات قد تكون للشخص نفسه. راجعها قبل المتابعة.',
  'patients.idempotency_key_reused': 'أُرسل هذا النموذج من قبل ببيانات مختلفة. ابدأ تسجيلًا جديدًا.',
  'patients.unchanged': 'لم يتغيّر شيء.',
  'patients.contact_exists': 'هذا الرقم مسجّل بالفعل في السجل.',
  'patients.contact_not_found': 'جهة الاتصال غير موجودة أو انتهت.',
  'patients.last_contact': 'يجب أن يبقى للسجل رقم جوال أو بريد إلكتروني واحد على الأقل.',
  'patients.related_not_found': 'السجل المرتبط غير موجود.',
  'patients.relationship_conflict': 'لا يمكن ربط السجل بنفسه، ولا إضافة الصلة نفسها مرتين.',
  'patients.relationship_not_found': 'الصلة غير موجودة أو انتهت.',
  'patients.already_archived': 'السجل مؤرشف بالفعل.',
  'patients.not_archived': 'السجل غير مؤرشف.',
  'patients.merge_not_allowed': 'لا يمكن دمج سجل في نفسه.',
  'patients.merge_not_found': 'عملية الدمج غير موجودة.',
  'patients.merge_not_reversible': 'يمكن إلغاء آخر دمج فقط، ومرة واحدة، والسجل الهدف ما زال حاليًا.',
  'patients.invalid_search': 'اكتب رقم سجل، أو 6 أرقام على الأقل من الجوال، أو حرفين على الأقل من الاسم.',
  'patients.search_rate_limited': 'بحث كثير خلال دقيقة. انتظر قليلًا ثم أعد المحاولة.',
  'auth.forbidden': 'لا تملك صلاحية هذا الإجراء.',
  'audit.unavailable': 'تعذّر تسجيل العملية في سجل التدقيق، فلم تُنفّذ.',
};

/** The server's stable problem code of a failed call, if it sent one. */
export function problemCode(error: unknown): string | null {
  const body = error instanceof HttpErrorResponse && typeof error.error === 'object' && error.error ? error.error : null;
  const code = body ? (body as Record<string, unknown>)['code'] : null;
  return typeof code === 'string' ? code : null;
}

/** The record or case moved on since it was loaded: what is on screen must be read again. */
export function isVersionConflict(error: unknown): boolean {
  const code = problemCode(error);
  return code === 'patients.version_mismatch' || code === 'patients.review_case_resolved';
}

/** Arabic text for a failed patient call. Never echoes names, phones or reasons. */
export function patientProblemText(error: unknown): string {
  const code = problemCode(error);
  return (code && PROBLEM_TEXT[code]) || 'تعذّر إتمام الطلب. حدّث البيانات وتحقّق قبل إعادة المحاولة.';
}
