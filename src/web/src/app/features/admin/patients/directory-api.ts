import { HttpErrorResponse } from '@angular/common/http';
import { IdentityStatus, PatientRecord } from './patients-api';

/** EDHR-002C directory contract (nonclinical). Terms, names and phones travel in request bodies only. */
export const DIRECTORY_SEARCH_URL = '/api/admin/patients/search';
export const DIRECTORY_RECENT_URL = '/api/admin/patients/recent';
export const MERGE_PREVIEW_URL = '/api/admin/patients/merge-preview';
export const MERGES_URL = '/api/admin/patients/merges';
export const PATIENT_SUMMARIES_URL = '/api/admin/appointments/patient-summaries';

export type RecordStatus = 'active' | 'archived' | 'merged';
export type DobPrecision = 'exact' | 'estimated';
export type PatientSex = 'male' | 'female';

export const SEX_LABEL: Record<PatientSex, string> = { male: 'ذكر', female: 'أنثى' };
export type RelationshipKind = 'parent' | 'guardian' | 'spouse' | 'child' | 'sibling' | 'emergency' | 'other';

export interface DirectoryItem {
  readonly id: string;
  readonly recordNumber: string;
  readonly fullName: string;
  readonly recordStatus: RecordStatus;
  readonly identityStatus: IdentityStatus;
  readonly ageYears: number | null;
  readonly dobPrecision: DobPrecision | null;
  readonly primaryPhone: string | null;
  readonly canonicalPatientId: string;
  readonly version: number;
}

/** No total count exists, by design. */
export interface DirectoryPage {
  readonly items: readonly DirectoryItem[];
  readonly nextCursor: string | null;
  readonly matchedBy: 'record_number' | 'phone' | 'name' | 'recent';
  readonly ageUnavailable: boolean;
}

export interface ProfileContact {
  readonly id: string;
  readonly phone: string;
  readonly isPrimary: boolean;
  readonly onlineSelfService: boolean;
  readonly createdAtUtc: string;
  readonly endedAtUtc: string | null;
}

export interface ProfileRelationship {
  readonly id: string;
  readonly patientId: string;
  readonly kind: RelationshipKind;
  readonly relatedPatientId: string | null;
  readonly relatedRecordNumber: string | null;
  readonly relatedFullName: string | null;
  readonly relatedName: string | null;
  readonly relatedPhone: string | null;
  readonly isPrimary: boolean;
  readonly createdAtUtc: string;
  readonly endedAtUtc: string | null;
}

export interface MergeHistoryItem {
  readonly id: string;
  readonly sourcePatientId: string;
  readonly sourceRecordNumber: string;
  readonly targetPatientId: string;
  readonly targetRecordNumber: string;
  readonly mergedAtUtc: string;
  readonly reversedAtUtc: string | null;
  readonly reversible: boolean;
}

export interface PatientProfile {
  readonly patient: PatientRecord;
  readonly recordStatus: RecordStatus;
  readonly canonicalPatientId: string;
  readonly canonicalRecordNumber: string | null;
  readonly dateOfBirth: string | null;
  readonly dobPrecision: DobPrecision | null;
  readonly ageStatus: 'known' | 'unknown' | 'unavailable';
  readonly email: string | null;
  readonly address: string | null;
  readonly createdAtUtc: string;
  readonly contacts: readonly ProfileContact[];
  readonly selfServicePhones: readonly string[];
  readonly relationships: readonly ProfileRelationship[];
  readonly relatedToThisRecord: readonly ProfileRelationship[];
  readonly clusterMembers: readonly { readonly id: string; readonly recordNumber: string; readonly fullName: string }[];
  readonly merges: readonly MergeHistoryItem[];
  readonly phoneSharingEnabled: boolean;
  readonly sex?: PatientSex | null;
  readonly patientConfirmationEnabled?: boolean;
}

export interface AppointmentSummary {
  readonly patientId: string;
  readonly appointments: number;
  readonly upcoming: number;
  readonly lastVisitStartUtc: string | null;
  readonly nextAppointmentStartUtc: string | null;
  readonly latestCreatedAtUtc: string | null;
}

export interface DuplicateCandidate {
  readonly id: string;
  readonly recordNumber: string;
  readonly fullName: string;
  readonly recordStatus: RecordStatus;
  readonly identityStatus: IdentityStatus;
  readonly dateOfBirth: string | null;
  readonly rules: readonly ('same_phone' | 'similar_name_dob' | 'similar_name_phone_suffix')[];
}

export interface Revision {
  readonly version: number;
  readonly action: string;
  readonly reason: string | null;
  readonly changedAtUtc: string;
}

export interface MergeSide {
  readonly profile: PatientProfile;
  readonly clusterIds: readonly string[];
  /** Null: Booking could not answer ("unavailable", never "none"). */
  readonly appointments: AppointmentSummary | null;
}

export interface MergePreview {
  readonly source: MergeSide;
  readonly target: MergeSide;
  readonly warnings: readonly string[];
}

export const RECORD_STATUS_LABEL: Record<RecordStatus, string> = {
  active: 'نشط',
  archived: 'مؤرشف',
  merged: 'مدموج في سجل آخر',
};

/** Labels only: none of them asserts legal authority or grants any access (OD-LEG-02). */
export const RELATIONSHIP_LABEL: Record<RelationshipKind, string> = {
  parent: 'والد/والدة',
  guardian: 'ولي أمر (تسمية فقط، بلا صلاحية قانونية)',
  spouse: 'زوج/زوجة',
  child: 'ابن/ابنة',
  sibling: 'أخ/أخت',
  emergency: 'جهة اتصال للطوارئ',
  other: 'أخرى',
};

export const CANDIDATE_RULE_LABEL: Record<DuplicateCandidate['rules'][number], string> = {
  same_phone: 'نفس رقم الجوال',
  similar_name_dob: 'اسم مشابه وتاريخ الميلاد نفسه',
  similar_name_phone_suffix: 'اسم مشابه وآخر أرقام الجوال نفسها',
};

export const REVISION_ACTION_LABEL: Record<string, string> = {
  identity_verified: 'تأكيد بيانات المريض',
  identity_corrected: 'تصحيح بيانات مؤكَّدة',
  identity_revoked: 'إلغاء التأكيد',
  identity_rejected: 'تسجيل عدم تطابق',
  registered: 'تسجيل',
  demographics: 'تعديل البيانات',
  archived: 'أرشفة',
  reactivated: 'إعادة تنشيط',
  merged_away: 'دُمج في سجل آخر',
  merge_target: 'دُمج فيه سجل آخر',
  merge_reversed: 'أُلغي الدمج',
  merge_target_reversed: 'أُلغي دمج سجل فيه',
  contact_added: 'إضافة رقم',
  contact_ended: 'إنهاء رقم',
  relationship_added: 'إضافة صلة',
  relationship_ended: 'إنهاء صلة',
};

/** Age text: an unknown date of birth is shown as unknown, an estimated one is flagged. Never guessed. */
export function profileAgeText(profile: Pick<PatientProfile, 'ageStatus' | 'dobPrecision' | 'patient'>): string {
  if (profile.ageStatus === 'unknown') return 'العمر غير معروف';
  if (profile.ageStatus === 'unavailable' || profile.patient.ageYears === null) return 'العمر غير متاح الآن';
  return profile.dobPrecision === 'estimated' ? `العمر ${profile.patient.ageYears} تقريبًا` : `العمر ${profile.patient.ageYears}`;
}

/** The canonical record a `patients.record_merged` answer points at, if any. */
export function canonicalOf(error: unknown): string | null {
  const body = error instanceof HttpErrorResponse && typeof error.error === 'object' && error.error ? (error.error as Record<string, unknown>) : null;
  return body && body['code'] === 'patients.record_merged' && typeof body['canonicalPatientId'] === 'string' ? body['canonicalPatientId'] : null;
}

/** The candidates of a `patients.duplicate_candidates` answer, or null. */
export function candidatesOf(error: unknown): readonly DuplicateCandidate[] | null {
  const body = error instanceof HttpErrorResponse && typeof error.error === 'object' && error.error ? (error.error as Record<string, unknown>) : null;
  return body && body['code'] === 'patients.duplicate_candidates' && Array.isArray(body['candidates'])
    ? (body['candidates'] as DuplicateCandidate[])
    : null;
}

/** A fresh idempotency key for one registration form (memory only, never stored). */
export function newIdempotencyKey(): string {
  return globalThis.crypto.randomUUID();
}
