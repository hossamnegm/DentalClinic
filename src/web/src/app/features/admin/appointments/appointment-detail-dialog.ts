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
  RescheduleOptions,
  STATUS_ACTION_LABEL,
  STATUS_LABEL,
  adminLoadError,
  ADMIN_LOAD_ERROR_TEXT,
  localDate,
  newOperationKey,
} from './admin-appointments-api';

type Mode = 'view' | 'cancel' | 'reschedule';

const ACTION_HISTORY_LABEL = { status_changed: 'تغيير الحالة', cancelled: 'إلغاء', rescheduled: 'نقل الموعد' } as const;

/**
 * Appointment detail for staff (native modal <dialog>: focus is kept inside, Escape closes). Shows the server's
 * current state, version and history, and only the actions the server says the current state allows. Every command
 * sends the version shown here (expectedVersion) and one Idempotency-Key per attempt; a retry of the same attempt
 * reuses the key. Nothing is shown as done before the server answers.
 */
@Component({
  selector: 'dc-appointment-detail-dialog',
  imports: [Icon],
  templateUrl: './appointment-detail-dialog.html',
  styleUrl: './appointment-detail-dialog.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AppointmentDetailDialog {
  private readonly http = inject(HttpClient);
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

  protected readonly statusLabel = STATUS_LABEL;
  protected readonly historyLabel = ACTION_HISTORY_LABEL;
  protected readonly time = localTime;
  protected readonly longDate = (iso: string) => formatLongDate(localDate(iso));
  protected readonly statusActions = computed(() =>
    (this.detail()?.allowedActions ?? []).filter((a) => a in STATUS_ACTION_LABEL),
  );
  protected readonly canCancel = computed(() => this.detail()?.allowedActions.includes('cancel') ?? false);
  protected readonly canReschedule = computed(() => this.detail()?.allowedActions.includes('reschedule') ?? false);
  protected readonly actionLabel = (action: AppointmentAction) => STATUS_ACTION_LABEL[action] ?? action;

  /** Opens the dialog for one appointment reference and loads it from the server. */
  open(reference: string): void {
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
    this.detail.set(null); // private data does not outlive the dialog
    this.options.set(null);
    this.resetForm();
    this.closed.emit();
  }

  protected async load(): Promise<void> {
    this.loading.set(true);
    this.loadError.set(null);
    try {
      this.detail.set(await firstValueFrom(this.http.get<AdminAppointmentDetail>(`${ADMIN_APPOINTMENTS_URL}/${this.reference}`)));
      this.stale.set(false);
    } catch (error) {
      this.loadError.set(ADMIN_LOAD_ERROR_TEXT[adminLoadError(error)]);
    } finally {
      this.loading.set(false);
    }
  }

  protected startCancel(): void {
    this.resetForm();
    this.mode.set('cancel');
  }

  protected startReschedule(): void {
    this.resetForm();
    this.mode.set('reschedule');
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
    this.selectedStart.set(null);
    await this.loadOptions();
  }

  /** Loads the server's free starts; keepError leaves a conflict message visible while refreshing. */
  protected async loadOptions(keepError = false): Promise<void> {
    this.optionsLoading.set(true);
    if (!keepError) this.error.set(null);
    try {
      this.options.set(
        await firstValueFrom(
          this.http.get<RescheduleOptions>(`${ADMIN_APPOINTMENTS_URL}/${this.reference}/reschedule-options`, {
            params: { date: this.rescheduleDate() },
          }),
        ),
      );
    } catch (error) {
      this.options.set(null);
      this.error.set(this.messageFor(error));
    } finally {
      this.optionsLoading.set(false);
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
    if (!this.selectedStart()) {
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
      this.notice.set(action === 'cancel' ? 'تم إلغاء الموعد.' : action === 'reschedule' ? 'تم نقل الموعد.' : 'تم تحديث حالة الموعد.');
      this.resetForm();
      this.changed.emit();
      await this.load();
    } catch (error) {
      const code = error instanceof HttpErrorResponse && typeof error.error?.code === 'string' ? (error.error.code as string) : null;
      this.stale.set(code === 'booking.appointment_version_mismatch' || code === 'booking.invalid_state_transition');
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

  private resetForm(): void {
    this.mode.set('view');
    this.reason.set('');
    this.error.set(null);
    this.selectedStart.set(null);
    this.attemptKey = null;
  }
}
