import { HttpErrorResponse } from '@angular/common/http';

/**
 * GET /api/admin/audit/access (EDHR-002A, FR-AUTH-04): newest first, keyset cursor, exact-code filters. Ids and codes
 * only; the server withholds appointment ids from a viewer without appointments.read. Kept in component memory only.
 */
export interface AccessAuditItem {
  readonly id: string;
  readonly occurredAtUtc: string;
  readonly actorKind: string;
  readonly staffAccountId: string | null;
  readonly sessionId: string | null;
  readonly permission: string | null;
  readonly action: string;
  readonly resourceType: string | null;
  readonly resourceId: string | null;
  readonly outcome: 'allowed' | 'denied';
  readonly route: string | null;
  readonly detail: string | null;
}

export interface AccessAuditPage {
  readonly items: readonly AccessAuditItem[];
  readonly nextCursor: string | null;
}

export const ACCESS_AUDIT_URL = '/api/admin/audit/access';

export interface AuditFilter {
  readonly outcome: string;
  readonly action: string;
  readonly staffAccountId: string;
}

export const NO_FILTER: AuditFilter = { outcome: '', action: '', staffAccountId: '' };

/** Only the filters that are set are sent. */
export function auditParams(filter: AuditFilter, cursor: string | null): Record<string, string> {
  const params: Record<string, string> = {};
  if (filter.outcome) params['outcome'] = filter.outcome;
  if (filter.action) params['action'] = filter.action;
  if (filter.staffAccountId) params['staffAccountId'] = filter.staffAccountId;
  if (cursor) params['cursor'] = cursor;
  return params;
}

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export const isStaffAccountId = (value: string) => UUID.test(value);

export const ACTION_LABELS: Record<string, string> = {
  request: 'طلب',
  list: 'عرض قائمة',
  read: 'عرض تفاصيل',
  create: 'إنشاء',
  release: 'تحرير أو إلغاء',
  status_change: 'تغيير حالة',
  cancel: 'إلغاء',
  reschedule: 'نقل موعد',
  grant_role: 'منح دور',
  revoke_role: 'سحب دور',
  link_doctor: 'ربط طبيب',
  unlink_doctor: 'فك ربط طبيب',
  bootstrap_owner: 'تعيين أول مالك',
  provision_account: 'إنشاء حساب',
  disable_account: 'تعطيل حساب',
  enable_account: 'تفعيل حساب',
  reset_password: 'تغيير كلمة المرور',
  revoke_sessions: 'إنهاء الجلسات',
};

export const RESOURCE_LABELS: Record<string, string> = {
  appointment: 'موعد',
  calendar_block: 'وقت محجوب',
  staff_account: 'حساب موظف',
  access_audit: 'سجل التدقيق',
  patient: 'سجل مريض',
  patient_channel: 'صلاحية رقم',
  patient_review: 'حالة مراجعة',
};

/** One action code means different things per resource. */
const RESOURCE_ACTION_LABELS: Record<string, string> = {
  'calendar_block:release': 'تحرير وقت محجوب',
  'patient_channel:release': 'إلغاء صلاحية رقم',
};

export function auditActionLabel(action: string, resourceType: string | null): string {
  return RESOURCE_ACTION_LABELS[`${resourceType}:${action}`] ?? ACTION_LABELS[action] ?? action;
}

export type AuditError = 'invalid' | 'forbidden' | 'audit_unavailable' | 'network' | 'server';

export function auditError(error: unknown): AuditError {
  if (!(error instanceof HttpErrorResponse) || error.status === 0) return 'network';
  const code = typeof error.error === 'object' && error.error !== null ? (error.error as Record<string, unknown>)['code'] : null;
  if (error.status === 400) return 'invalid';
  if (error.status === 403) return 'forbidden';
  if (error.status === 503 && code === 'audit.unavailable') return 'audit_unavailable';
  return 'server';
}

export const AUDIT_ERROR_TEXT: Record<AuditError, string> = {
  invalid: 'تعذّر تطبيق التصفية. راجع القيم ثم أعد المحاولة.',
  forbidden: 'ليست لديك صلاحية لعرض سجل التدقيق.',
  audit_unavailable: 'تعذّر تسجيل هذا الاطلاع في سجل التدقيق، لذلك لم تُعرض البيانات. أعد المحاولة بعد قليل.',
  network: 'تعذّر الاتصال بالخادم. تحقّق من الاتصال ثم أعد المحاولة.',
  server: 'حدث خطأ غير متوقع أثناء تحميل السجل. أعد المحاولة بعد قليل.',
};
