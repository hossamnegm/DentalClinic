import { DatePipe } from '@angular/common';
import { HttpClient, HttpHeaders, HttpParams } from '@angular/common/http';
import { ChangeDetectionStrategy, ChangeDetectorRef, Component, DestroyRef, ElementRef, computed, effect, inject, input, output, signal, untracked, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { firstValueFrom } from 'rxjs';
import { AdminAuth } from '../auth/admin-auth';
import { CONFIRMATION_ACTION_LABEL, CONFIRMATION_EVENT_LABEL, ConfirmationAction, ConfirmationEvent, ConfirmationHistory, ConfirmationResult, RejectionReason, confirmationNeedsReload } from './confirmation-api';
import { PatientProfile, PatientSex, SEX_LABEL, newIdempotencyKey } from './directory-api';
import { IDENTITY_STATUS_LABEL, PATIENTS_URL, patientProblemText } from './patients-api';

/** V-2: all private state and retry keys live in this component, never in URLs or browser storage. */
@Component({
  selector: 'dc-patient-confirmation-panel',
  imports: [DatePipe],
  template: `
    @if (auth.can('patients.write')) {
      <section class="confirmation" aria-labelledby="confirmation-title">
        <h2 id="confirmation-title">تأكيد بيانات المريض</h2>
        <p class="confirmation__badge">{{ identityLabel[profile().patient.identityStatus] }}</p>
        @if (!profile().patientConfirmationEnabled) {
          <p class="dc-notice" role="status">تأكيد بيانات المريض غير مفعّل.</p>
        } @else if (!auth.can('patients.identity.attest')) {
          <p class="dc-hint">التأكيد والتصحيح وإلغاء التأكيد متاحة للطبيب أو مدير العيادة.</p>
        } @else {
          @if (profile().recordStatus !== 'active' || profile().patient.identityStatus === 'quarantined') {
            <p class="dc-hint">لا يمكن تأكيد بيانات سجل مؤرشف أو مدموج أو معزول للمراجعة.</p>
          }
          @if (!complete() && available('confirm')) {
            <p class="dc-notice">يلزم تسجيل الجنس وتاريخ ميلاد دقيق قبل التأكيد؛ التاريخ التقريبي لا يكفي.</p>
            <button type="button" class="dc-btn dc-btn--secondary" (click)="editDetails()">استكمال البيانات</button>
          }
          <div class="confirmation__actions">
            @for (a of actions; track a) {
              @if (available(a)) {
                <button type="button" class="dc-btn dc-btn--secondary" [disabled]="busy() || needsRefresh()" (click)="start(a)">{{ actionLabel[a] }}</button>
              }
            }
          </div>
          @if (profile().patient.identityStatus === 'verified') {
            <p class="dc-hint">عند اكتشاف عدم تطابق، ألغِ التأكيد أولًا ثم سجّل عدم التطابق.</p>
          }
        }

        @if (auth.can('patients.identity.attest')) {
          @if (lastConfirmation(); as last) {
            <p>آخر تأكيد: <bdi dir="ltr">{{ last.createdAtUtc | date: 'medium' }}</bdi> · الموظف <bdi dir="ltr">{{ last.actorStaffId }}</bdi></p>
          }
          <button type="button" class="dc-btn dc-btn--ghost" [disabled]="historyBusy()" (click)="loadHistory(true)">عرض سجل التأكيد</button>
          @if (historyBusy()) { <p role="status">جارٍ تحميل سجل التأكيد…</p> }
          @if (history(); as events) {
            <ol class="confirmation__history">
              @for (entry of events; track entry.id) {
                <li>
                  <strong>{{ eventLabel[entry.action] }}</strong> · <bdi dir="ltr">{{ entry.createdAtUtc | date: 'medium' }}</bdi>
                  <span> · الموظف <bdi dir="ltr">{{ entry.actorStaffId }}</bdi></span>
                  @if (entry.fullName) { <p>{{ entry.fullName }} · <bdi dir="ltr">{{ entry.dateOfBirth }}</bdi> · {{ entry.sex ? sexLabel[entry.sex] : '' }}</p> }
                  @if (entry.reason) { <p>{{ entry.reason }}</p> }
                  @if (entry.reasonCode) { <p>{{ rejectionLabel[entry.reasonCode] ?? entry.reasonCode }}</p> }
                  @if (entry.note) { <p>{{ entry.note }}</p> }
                </li>
              } @empty { <li>لا توجد أحداث تأكيد مسجلة.</li> }
            </ol>
            @if (nextCursor()) { <button type="button" class="dc-btn dc-btn--ghost" [disabled]="historyBusy()" (click)="loadHistory()">المزيد من سجل التأكيد</button> }
          }
          @if (historyError()) { <p role="alert">{{ historyError() }}</p> }
        }

        @if (notice()) { <p role="status" aria-live="polite">{{ notice() }}</p> }
        @if (needsRefresh() && !action()) { <button type="button" class="dc-btn dc-btn--secondary" (click)="reload()">إعادة تحميل السجل</button> }

        <dialog #operationDialog class="confirmation__dialog" aria-labelledby="confirmation-dialog-title" (cancel)="cancel($event)" (close)="closed()">
          @if (action(); as a) {
            <form novalidate autocomplete="off" (submit)="submit($event)">
              <h2 id="confirmation-dialog-title">{{ actionLabel[a] }}</h2>
              @if (a === 'confirm') {
                <dl>
                  <dt>الاسم الكامل</dt><dd>{{ profile().patient.fullName }}</dd>
                  <dt>تاريخ الميلاد</dt><dd><bdi dir="ltr">{{ profile().dateOfBirth ?? 'غير معروف' }}</bdi>{{ profile().dobPrecision === 'estimated' ? ' (تقريبي)' : '' }}</dd>
                  <dt>الجنس</dt><dd>{{ profile().sex ? sexLabel[profile().sex!] : 'غير مسجّل' }}</dd>
                </dl>
                @if (!complete()) {
                  <p class="dc-notice">البيانات غير مكتملة أو تاريخ الميلاد تقريبي.</p>
                  <button type="button" class="dc-btn dc-btn--secondary" (click)="editDetails()">استكمال البيانات</button>
                }
              }
              @if (a === 'correct') {
                <label class="dc-label" for="confirmation-name">الاسم الكامل الصحيح</label>
                <input id="confirmation-name" class="dc-input" required minlength="2" maxlength="100" [disabled]="busy()" [value]="name()" (input)="name.set($any($event.target).value)" />
                <label class="dc-label" for="confirmation-dob">تاريخ الميلاد الصحيح (دقيق)</label>
                <input id="confirmation-dob" class="dc-input dc-ltr" type="date" required min="1900-01-01" [disabled]="busy()" [value]="dob()" (input)="dob.set($any($event.target).value)" />
                <label class="dc-label" for="confirmation-sex">الجنس</label>
                <select id="confirmation-sex" class="dc-input" required [disabled]="busy()" [value]="sex()" (change)="sex.set($any($event.target).value)">
                  <option value="">اختر الجنس</option><option value="male">ذكر</option><option value="female">أنثى</option>
                </select>
              }
              @if (a === 'confirm' || a === 'correct') {
                <p>هل ذكر المريض الاسم وتاريخ الميلاد والجنس وهي مطابقة؟</p>
                <label><input id="confirmation-present" type="checkbox" [disabled]="busy()" [checked]="present()" (change)="present.set($any($event.target).checked)" /> المريض حاضر وقد ذكر هذه البيانات وهي مطابقة</label>
              }
              @if (a === 'correct' || a === 'revoke') {
                <label class="dc-label" for="confirmation-reason">السبب (مطلوب، بدون تفاصيل طبية)</label>
                <textarea id="confirmation-reason" class="dc-input" rows="2" required maxlength="500" [disabled]="busy()" [value]="reason()" (input)="reason.set($any($event.target).value)"></textarea>
              }
              @if (a === 'reject') {
                <p class="dc-notice">يسجّل هذا الإجراء عدم التطابق ويفتح حالة للمراجعة؛ لا يؤكد المريض ولا يغيّر بياناته.</p>
                <label class="dc-label" for="confirmation-reason-code">نوع عدم التطابق</label>
                <select id="confirmation-reason-code" class="dc-input" [disabled]="busy()" [value]="reasonCode()" (change)="reasonCode.set($any($event.target).value)">
                  <option value="details_mismatch">بيانات غير متطابقة</option><option value="different_person">شخص مختلف</option><option value="other">سبب آخر</option>
                </select>
              }
              <p id="confirmation-document-warning" class="dc-hint">لا تُدخل أرقام وثائق الهوية أو تفاصيل طبية في السبب أو الملاحظة.</p>
              @if (a !== 'revoke') {
                <label class="dc-label" for="confirmation-note">ملاحظة {{ a === 'reject' && reasonCode() === 'other' ? '(مطلوبة للسبب الآخر)' : '(اختيارية)' }}</label>
                <textarea id="confirmation-note" class="dc-input" rows="2" maxlength="300" aria-describedby="confirmation-document-warning" [disabled]="busy()" [value]="note()" (input)="note.set($any($event.target).value)"></textarea>
              }
              @if (error()) { <p #errorSummary class="confirmation__error" role="alert" tabindex="-1">{{ error() }}</p> }
              @if (needsRefresh()) { <button type="button" class="dc-btn dc-btn--secondary" (click)="reload()">إعادة تحميل السجل</button> }
              <div class="confirmation__actions">
                <button type="submit" class="dc-btn dc-btn--primary" [disabled]="busy() || needsRefresh() || !valid()">{{ busy() ? 'جارٍ الحفظ…' : 'حفظ' }}</button>
                <button type="button" class="dc-btn dc-btn--ghost" [disabled]="busy()" (click)="close()">تراجع</button>
              </div>
            </form>
          }
        </dialog>
      </section>
    }
  `,
  styles: `
    :host { display: block; inline-size: 100%; min-inline-size: 0; }
    .confirmation { display: grid; gap: .65rem; padding: 1rem; border: 1px solid var(--dc-color-border, #d8d8d8); border-radius: .75rem; min-inline-size: 0; overflow-wrap: anywhere; }
    .confirmation__badge { font-weight: 700; }
    .confirmation__actions { display: flex; flex-wrap: wrap; gap: .5rem; }
    .confirmation__dialog { inline-size: min(34rem, calc(100vw - 2rem)); max-inline-size: calc(100vw - 2rem); max-block-size: calc(100dvh - 2rem); box-sizing: border-box; border: 0; border-radius: .75rem; padding: 1.25rem; overflow: auto; color: inherit; background: var(--dc-color-surface, #fff); }
    .confirmation__dialog::backdrop { background: rgb(0 0 0 / .45); }
    .confirmation__dialog form { display: grid; gap: .65rem; min-inline-size: 0; }
    .confirmation__dialog input:not([type=checkbox]), .confirmation__dialog select, .confirmation__dialog textarea { inline-size: 100%; min-inline-size: 0; box-sizing: border-box; }
    .confirmation__dialog dd { margin-inline-start: 0; overflow-wrap: anywhere; }
    .confirmation__history { padding-inline-start: 1.25rem; }
    .confirmation__history li { margin-block-end: .75rem; }
    .confirmation__history p { white-space: pre-wrap; }
    .confirmation__error { color: var(--dc-color-danger, #b3261e); }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class PatientConfirmationPanel {
  readonly profile = input.required<PatientProfile>();
  readonly updated = output<void>();
  readonly editDemographics = output<void>();
  protected readonly auth = inject(AdminAuth);
  private readonly http = inject(HttpClient);
  private readonly destroyRef = inject(DestroyRef);
  private readonly cdr = inject(ChangeDetectorRef);
  private readonly dialog = viewChild<ElementRef<HTMLDialogElement>>('operationDialog');
  private readonly errorSummary = viewChild<ElementRef<HTMLElement>>('errorSummary');
  private epoch = 0;
  private contextKey = '';
  private attempt: { signature: string; key: string } | null = null;

  protected readonly action = signal<ConfirmationAction | null>(null);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly notice = signal<string | null>(null);
  protected readonly needsRefresh = signal(false);
  protected readonly present = signal(false);
  protected readonly name = signal('');
  protected readonly dob = signal('');
  protected readonly sex = signal<PatientSex | ''>('');
  protected readonly reason = signal('');
  protected readonly reasonCode = signal<RejectionReason>('details_mismatch');
  protected readonly note = signal('');
  protected readonly history = signal<readonly ConfirmationEvent[] | null>(null);
  protected readonly nextCursor = signal<string | null>(null);
  protected readonly historyBusy = signal(false);
  protected readonly historyError = signal<string | null>(null);
  protected readonly actions: readonly ConfirmationAction[] = ['confirm', 'correct', 'revoke', 'reject'];
  protected readonly identityLabel = IDENTITY_STATUS_LABEL;
  protected readonly sexLabel = SEX_LABEL;
  protected readonly actionLabel = CONFIRMATION_ACTION_LABEL;
  protected readonly eventLabel = CONFIRMATION_EVENT_LABEL;
  protected readonly rejectionLabel: Record<string, string> = { details_mismatch: 'بيانات غير متطابقة', different_person: 'شخص مختلف', other: 'سبب آخر', quarantined: 'عزل للمراجعة' };
  protected readonly complete = computed(() => !!this.profile().dateOfBirth && this.profile().dobPrecision === 'exact' && !!this.profile().sex);
  protected readonly lastConfirmation = computed(() => this.history()?.find(e => e.action === 'verified' || e.action === 'corrected'));
  protected readonly valid = computed(() => {
    switch (this.action()) {
      case 'confirm': return this.complete() && this.present();
      case 'correct': return this.present() && this.name().trim().length >= 2 && !!this.dob() && !!this.sex() && !!this.reason().trim();
      case 'revoke': return !!this.reason().trim();
      case 'reject': return this.reasonCode() !== 'other' || !!this.note().trim();
      default: return false;
    }
  });

  constructor() {
    effect(() => {
      const p = this.profile();
      const readable = this.auth.can('patients.write');
      const attest = this.auth.can('patients.identity.attest');
      const key = `${p.patient.id}:${p.patient.version}:${p.patientConfirmationEnabled}:${readable}:${attest}`;
      if (key === this.contextKey) return;
      const changedRecord = this.contextKey.split(':')[0] !== p.patient.id;
      this.contextKey = key;
      untracked(() => {
        ++this.epoch;
        this.close();
        this.busy.set(false);
        this.needsRefresh.set(false);
        this.history.set(null);
        this.nextCursor.set(null);
        this.historyBusy.set(false);
        this.historyError.set(null);
        if (changedRecord || !readable) this.notice.set(null);
        if (readable && attest && p.patient.identityStatus === 'verified') void this.loadHistory(true);
      });
    });
    this.destroyRef.onDestroy(() => { ++this.epoch; this.clearDraft(); this.history.set(null); });
  }

  protected available(action: ConfirmationAction): boolean {
    const p = this.profile();
    if (!this.auth.can('patients.write') || !this.auth.can('patients.identity.attest') || !p.patientConfirmationEnabled || p.recordStatus === 'merged') return false;
    if (action === 'revoke') return p.patient.identityStatus === 'verified'; // Revocation also works on an archived record.
    if (p.recordStatus !== 'active' || p.patient.identityStatus === 'quarantined') return false;
    return action === 'correct' ? p.patient.identityStatus === 'verified' : p.patient.identityStatus !== 'verified';
  }

  protected start(action: ConfirmationAction): void {
    if (!this.available(action) || this.busy() || this.needsRefresh()) return;
    this.clearDraft();
    this.action.set(action);
    this.name.set(this.profile().patient.fullName);
    this.dob.set(this.profile().dateOfBirth ?? '');
    this.sex.set(this.profile().sex ?? '');
    this.cdr.detectChanges();
    this.dialog()?.nativeElement.showModal();
  }

  protected close(): void {
    const dialog = this.dialog()?.nativeElement;
    if (dialog?.open) dialog.close();
    this.clearDraft();
  }

  protected cancel(event: Event): void {
    if (this.busy()) event.preventDefault();
    else this.close();
  }

  protected closed(): void { if (!this.dialog()?.nativeElement.open) this.clearDraft(); }
  protected reload(): void { this.close(); this.updated.emit(); }
  protected editDetails(): void { this.close(); this.editDemographics.emit(); }

  protected async submit(event: Event): Promise<void> {
    event.preventDefault();
    const action = this.action();
    if (!action || this.busy() || this.needsRefresh() || !this.available(action) || !this.valid()) return;
    const p = this.profile();
    const epoch = this.epoch;
    const confirmed = {
      expectedVersion: p.patient.version, method: 'in_person_patient_confirmation', inPersonConfirmed: true,
      fullName: action === 'correct' ? this.name().trim() : p.patient.fullName,
      dateOfBirth: action === 'correct' ? this.dob() : p.dateOfBirth,
      dobPrecision: 'exact', sex: action === 'correct' ? this.sex() : p.sex, note: this.note().trim() || null,
    };
    const body = action === 'confirm' ? confirmed
      : action === 'correct' ? { ...confirmed, reason: this.reason().trim() }
      : action === 'revoke' ? { expectedVersion: p.patient.version, reason: this.reason().trim() }
      : { expectedVersion: p.patient.version, reasonCode: this.reasonCode(), note: this.note().trim() || null };
    const signature = JSON.stringify({ action, patientId: p.patient.id, body });
    if (this.attempt?.signature !== signature) this.attempt = { signature, key: newIdempotencyKey() };
    const suffix = { confirm: '', correct: '/correction', revoke: '/revocation', reject: '/rejection' }[action];
    this.busy.set(true);
    this.error.set(null);
    try {
      await firstValueFrom(this.http.post<ConfirmationResult>(`${PATIENTS_URL}/${p.patient.id}/identity-verification${suffix}`, body,
        { headers: new HttpHeaders({ 'Idempotency-Key': this.attempt.key }) }).pipe(takeUntilDestroyed(this.destroyRef)));
      if (epoch !== this.epoch || this.destroyRef.destroyed) return;
      this.close();
      this.needsRefresh.set(true);
      this.notice.set(action === 'reject' ? 'تم تسجيل عدم التطابق وإحالته إلى قائمة المراجعة.' : 'تم حفظ إجراء تأكيد البيانات.');
      this.updated.emit();
    } catch (failure) {
      if (epoch !== this.epoch || this.destroyRef.destroyed) return;
      this.needsRefresh.set(confirmationNeedsReload(failure));
      this.error.set(patientProblemText(failure));
      this.cdr.detectChanges();
      this.errorSummary()?.nativeElement.focus();
    } finally {
      if (epoch === this.epoch && !this.destroyRef.destroyed) this.busy.set(false);
    }
  }

  protected async loadHistory(reset = false): Promise<void> {
    if (!this.auth.can('patients.write') || !this.auth.can('patients.identity.attest') || this.historyBusy()) return;
    const epoch = this.epoch;
    const p = this.profile();
    let params = new HttpParams().set('limit', 20);
    if (!reset && this.nextCursor()) params = params.set('cursor', this.nextCursor()!);
    this.historyBusy.set(true);
    this.historyError.set(null);
    try {
      const page = await firstValueFrom(this.http.get<ConfirmationHistory>(`${PATIENTS_URL}/${p.patient.id}/identity-verifications`, { params }).pipe(takeUntilDestroyed(this.destroyRef)));
      if (epoch !== this.epoch || this.destroyRef.destroyed) return;
      this.history.set(reset ? page.items : [...(this.history() ?? []), ...page.items]);
      this.nextCursor.set(page.nextCursor);
    } catch {
      if (epoch === this.epoch && !this.destroyRef.destroyed) this.historyError.set('تعذّر تحميل سجل التأكيد. أعد المحاولة.');
    } finally {
      if (epoch === this.epoch && !this.destroyRef.destroyed) this.historyBusy.set(false);
    }
  }

  private clearDraft(): void {
    this.action.set(null);
    this.present.set(false);
    this.name.set('');
    this.dob.set('');
    this.sex.set('');
    this.reason.set('');
    this.reasonCode.set('details_mismatch');
    this.note.set('');
    this.error.set(null);
    this.attempt = null;
  }
}
