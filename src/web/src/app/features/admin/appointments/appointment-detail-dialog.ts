import { HttpClient, HttpErrorResponse, HttpHeaders } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, ElementRef, computed, inject, input, output, signal, viewChild } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { Icon } from '../../../shared/ui/icon/icon';
import { formatLongDate, localTime } from '../../public/booking/booking-api';
import {
  ADMIN_APPOINTMENTS_URL,
  AdminAppointmentDetail,
  AppointmentAction,
  COMMAND_ERROR_TEXT,
  NO_SHOW_GRACE_MINUTES,
  RescheduleOptions,
  STATUS_ACTION_LABEL,
  STATUS_LABEL,
  adminLoadError,
  ADMIN_LOAD_ERROR_TEXT,
  localDate,
  newOperationKey,
} from './admin-appointments-api';
import { AdminAuth } from '../auth/admin-auth';
import { AppointmentSubjectSection } from '../patients/appointment-subject';

type Mode = 'view' | 'cancel' | 'reschedule' | 'no_show';

const ACTION_HISTORY_LABEL = { status_changed: 'تغيير الحالة', cancelled: 'إلغاء', rescheduled: 'نقل الموعد' } as const;

/**
 * Appointment detail for staff (native modal <dialog>: focus is kept inside, Escape closes). Shows the server's
 * current state, version and history, and only the actions the server says the current state allows. Every command
 * sends the version shown here (expectedVersion) and one Idempotency-Key per attempt; a retry of the same attempt
 * reuses the key. Nothing is shown as done before the server answers.
 */
@Component({
  selector: 'dc-appointment-detail-dialog',
  imports: [Icon, AppointmentSubjectSection],
  templateUrl: './appointment-detail-dialog.html',
  styleUrl: './appointment-detail-dialog.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AppointmentDetailDialog {
  private readonly http = inject(HttpClient);
  private readonly auth = inject(AdminAuth);
  /** Without appointments.manage an empty action list is about the account, not only the appointment's state. */
  protected readonly canManage = computed(() => this.auth.can('appointments.manage'));
  private readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('dialog');

  /** Emitted after any committed change so the list/dashboard reloads from the server. */
  readonly changed = output<void>();
  readonly closed = output<void>();

  protected readonly detail = signal<AdminAppointmentDetail | null>(null);
  protected readonly loading = signal(false);
  protected readonly loadError = signal<string | null>(null);
  protected readonly mode = signal<Mode>('view');
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly stale = signal(false);
  protected readonly notice = signal<string | null>(null);
  protected readonly reason = signal('');
  protected readonly options = signal<RescheduleOptions | null>(null);
  protected readonly optionsLoading = signal(false);
  protected readonly selectedStart = signal<string | null>(null);
  protected readonly rescheduleDate = signal('');

  private reference = '';
  private attemptKey: string | null = null;
  /**
   * Monotonic request ids. Only the response of the LATEST request may touch state: an older reschedule-options or
   * detail response (another date, another appointment, or a closed dialog) is discarded when it arrives.
   */
  private optionsRequest = 0;
  private detailRequest = 0;

  protected readonly statusLabel = STATUS_LABEL;
  protected readonly historyLabel = ACTION_HISTORY_LABEL;
  protected readonly time = localTime;
  protected readonly longDate = (iso: string) => formatLongDate(localDate(iso));
  protected readonly statusActions = computed(() =>
    (this.detail()?.allowedActions ?? []).filter((a) => a in STATUS_ACTION_LABEL),
  );
  protected readonly canCancel = computed(() => this.detail()?.allowedActions.includes('cancel') ?? false);
  protected readonly canReschedule = computed(() => this.detail()?.allowedActions.includes('reschedule') ?? false);
  /** DEC-026: offered only when the server, with its own clock, says the 15-minute grace has passed. */
  protected readonly canNoShow = computed(() => this.detail()?.allowedActions.includes('no_show') ?? false);
  /**
   * The appointment has started (the server no longer offers a reschedule) but the grace has not passed yet: show
   * when No-show becomes possible. Re-opening or refreshing asks the server again; it never unlocks by itself.
   */
  protected readonly noShowFrom = computed(() => {
    const d = this.detail();
    if (!d || d.status !== 'confirmed' || this.canNoShow() || d.allowedActions.includes('reschedule') || !d.noShowAllowedFromUtc) return null;
    return shiftLocalTime(d.startLocal, NO_SHOW_GRACE_MINUTES);
  });
  protected readonly actionLabel = (action: AppointmentAction) => STATUS_ACTION_LABEL[action] ?? action;

  /** Opens the dialog for one appointment reference and loads it from the server. */
  open(reference: string): void {
    this.invalidateRequests();
    this.reference = reference;
    this.resetForm();
    this.notice.set(null);
    this.detail.set(null);
    const element = this.dialog().nativeElement;
    if (!element.open) element.showModal();
    void this.load();
  }

  protected close(): void {
    this.dialog().nativeElement.close();
  }

  protected onClosed(): void {
    this.invalidateRequests();
    this.detail.set(null); // private data does not outlive the dialog
    this.options.set(null);
    this.resetForm();
    this.closed.emit();
  }

  protected async load(): Promise<void> {
    const id = ++this.detailRequest;
    this.loading.set(true);
    this.loadError.set(null);
    try {
      const detail = await firstValueFrom(this.http.get<AdminAppointmentDetail>(`${ADMIN_APPOINTMENTS_URL}/${this.reference}`));
      if (id !== this.detailRequest) return;
      this.detail.set(detail);
      this.stale.set(false);
    } catch (error) {
      if (id === this.detailRequest) this.loadError.set(ADMIN_LOAD_ERROR_TEXT[adminLoadError(error)]);
    } finally {
      if (id === this.detailRequest) this.loading.set(false);
    }
  }

  /** A recorded visit subject: reload from the server. */
  protected onSubjectChanged(): void {
    this.changed.emit();
    void this.load();
  }

  protected startCancel(): void {
    this.resetForm();
    this.mode.set('cancel');
  }

  protected startNoShow(): void {
    this.resetForm();
    this.mode.set('no_show');
  }

  protected confirmNoShow(): Promise<void> {
    const reason = this.reason().trim();
    return this.send('status', reason ? { status: 'no_show', reason } : { status: 'no_show' });
  }

  protected startReschedule(): void {
    this.resetForm();
    this.mode.set('reschedule');
    this.options.set(null);
    const current = this.detail();
    if (current) {
      this.rescheduleDate.set(localDate(current.startLocal));
      void this.loadOptions();
    }
  }

  protected backToView(): void {
    this.resetForm();
  }

  protected setReason(value: string): void {
    this.reason.set(value);
    this.attemptKey = null; // a different request is a new attempt
  }

  protected selectStart(value: string): void {
    this.selectedStart.set(value);
    this.attemptKey = null;
  }

  protected async pickDate(value: string): Promise<void> {
    if (!/^\d{4}-\d{2}-\d{2}$/.test(value)) return;
    this.rescheduleDate.set(value);
    this.selectedStart.set(null); // a slot of another date must never stay selected
    this.options.set(null); // nor stay visible while the new date loads
    this.attemptKey = null;
    await this.loadOptions();
  }

  /** Loads the server's free starts; keepError leaves a conflict message visible while refreshing. */
  protected async loadOptions(keepError = false): Promise<void> {
    const id = ++this.optionsRequest;
    const date = this.rescheduleDate();
    this.optionsLoading.set(true);
    if (!keepError) this.error.set(null);
    try {
      const options = await firstValueFrom(
        this.http.get<RescheduleOptions>(`${ADMIN_APPOINTMENTS_URL}/${this.reference}/reschedule-options`, { params: { date } }),
      );
      if (id !== this.optionsRequest) return; // superseded: another date or appointment was chosen meanwhile
      this.options.set(options);
    } catch (error) {
      if (id !== this.optionsRequest) return;
      this.options.set(null);
      this.error.set(this.messageFor(error));
    } finally {
      if (id === this.optionsRequest) this.optionsLoading.set(false);
    }
  }

  protected changeStatus(status: AppointmentAction): Promise<void> {
    return this.send('status', { status });
  }


  protected confirmCancel(): Promise<void> {
    if (!this.reason().trim()) {
      this.error.set('اكتب سبب الإلغاء.');
      return Promise.resolve();
    }
    return this.send('cancel', { reason: this.reason().trim() });
  }

  protected confirmReschedule(): Promise<void> {
    const shown = this.options();
    const start = this.selectedStart();
    // Defence in depth: the start must be one of the slots listed for the date shown in the date field.
    if (!start || !shown || shown.date !== this.rescheduleDate() || !shown.slots.some((s) => s.startAtUtc === start)) {
      this.selectedStart.set(null);
      this.error.set('اختر وقتًا جديدًا من القائمة.');
      return Promise.resolve();
    }
    if (!this.reason().trim()) {
      this.error.set('اكتب سبب النقل.');
      return Promise.resolve();
    }
    return this.send('reschedule', { startAtUtc: this.selectedStart(), reason: this.reason().trim() });
  }

  private async send(action: 'status' | 'cancel' | 'reschedule', body: Record<string, unknown>): Promise<void> {
    const current = this.detail();
    if (!current || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.attemptKey ??= newOperationKey(); // reused only if this exact attempt is retried
    try {
      await firstValueFrom(
        this.http.post(
          `${ADMIN_APPOINTMENTS_URL}/${this.reference}/${action}`,
          { ...body, expectedVersion: current.version },
          { headers: new HttpHeaders({ 'Idempotency-Key': this.attemptKey }) },
        ),
      );
      this.notice.set(
        action === 'cancel'
          ? 'تم إلغاء الموعد.'
          : action === 'reschedule'
            ? 'تم نقل الموعد.'
            : body['status'] === 'no_show'
              ? 'تم تسجيل عدم حضور المريض. بقي وقت الموعد محجوزًا.'
              : 'تم تحديث حالة الموعد.',
      );
      this.resetForm();
      this.changed.emit();
      await this.load();
    } catch (error) {
      const code = error instanceof HttpErrorResponse && typeof error.error?.code === 'string' ? (error.error.code as string) : null;
      this.stale.set(
        code === 'booking.appointment_version_mismatch' || code === 'booking.invalid_state_transition' || code === 'booking.no_show_grace_not_elapsed',
      );
      if (code) this.attemptKey = null; // the server answered: the next submit is a new attempt
      this.error.set(this.messageFor(error));
      if (code === 'booking.slot_unavailable') {
        this.selectedStart.set(null);
        void this.loadOptions(true);
      }
    } finally {
      this.busy.set(false);
    }
  }

  protected async reloadAfterConflict(): Promise<void> {
    this.resetForm();
    await this.load();
  }

  private messageFor(error: unknown): string {
    if (error instanceof HttpErrorResponse) {
      const code = typeof error.error?.code === 'string' ? (error.error.code as string) : null;
      if (code && COMMAND_ERROR_TEXT[code]) return COMMAND_ERROR_TEXT[code];
      if (error.status === 400) return 'تحقّق من البيانات المدخلة ثم حاول مرة أخرى.';
    }
    return ADMIN_LOAD_ERROR_TEXT[adminLoadError(error)];
  }

  private invalidateRequests(): void {
    this.optionsRequest++;
    this.detailRequest++;
    this.optionsLoading.set(false);
    this.loading.set(false);
  }

  private resetForm(): void {
    this.mode.set('view');
    this.reason.set('');
    this.error.set(null);
    this.selectedStart.set(null);
    this.attemptKey = null;
  }
}

/** "HH:mm" of a clinic-local ISO timestamp plus some minutes (display only; the server decides eligibility). */
export function shiftLocalTime(isoLocal: string, minutes: number): string {
  const [h, m] = isoLocal.slice(11, 16).split(':').map(Number);
  const total = (h * 60 + m + minutes) % (24 * 60);
  return `${String(Math.floor(total / 60)).padStart(2, '0')}:${String(total % 60).padStart(2, '0')}`;
}
