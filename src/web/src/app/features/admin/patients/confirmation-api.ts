import { IdentityStatus, problemCode } from './patients-api';
import { PatientSex } from './directory-api';

export type ConfirmationAction = 'confirm' | 'correct' | 'revoke' | 'reject';
export type RejectionReason = 'details_mismatch' | 'different_person' | 'other';

export interface ConfirmationResult {
  readonly eventId: string;
  readonly version: number;
  readonly identityStatus: IdentityStatus;
  readonly reviewCaseId: string | null;
  readonly replayed: boolean;
}

export interface ConfirmationEvent {
  readonly id: string;
  readonly patientVersion: number;
  readonly action: 'verified' | 'corrected' | 'revoked' | 'rejected';
  readonly method: 'in_person_patient_confirmation' | null;
  readonly inPersonConfirmed: boolean | null;
  readonly fullName: string | null;
  readonly dateOfBirth: string | null;
  readonly dobPrecision: 'exact' | null;
  readonly sex: PatientSex | null;
  readonly reasonCode: string | null;
  readonly reason: string | null;
  readonly note: string | null;
  readonly actorStaffId: string;
  readonly createdAtUtc: string;
}

export interface ConfirmationHistory {
  readonly items: readonly ConfirmationEvent[];
  readonly nextCursor: string | null;
}

export const CONFIRMATION_ACTION_LABEL: Record<ConfirmationAction, string> = {
  confirm: 'تأكيد بيانات المريض',
  correct: 'تصحيح بيانات مؤكَّدة',
  revoke: 'إلغاء التأكيد',
  reject: 'تسجيل عدم تطابق',
};

export const CONFIRMATION_EVENT_LABEL: Record<ConfirmationEvent['action'], string> = {
  verified: CONFIRMATION_ACTION_LABEL.confirm,
  corrected: CONFIRMATION_ACTION_LABEL.correct,
  revoked: CONFIRMATION_ACTION_LABEL.revoke,
  rejected: CONFIRMATION_ACTION_LABEL.reject,
};

/** A changed record/state must be read and reviewed again; a failed write is never retried automatically. */
export function confirmationNeedsReload(error: unknown): boolean {
  return [
    'patients.version_mismatch', 'patients.identity_values_changed', 'patients.identity_already_verified',
    'patients.identity_not_verified', 'patients.record_archived', 'patients.record_merged',
    'patients.record_quarantined', 'patients.verification_disabled', 'patients.identity_fields_incomplete',
  ].includes(problemCode(error) ?? '');
}
