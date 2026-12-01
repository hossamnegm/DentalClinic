import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, inject, input, output, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { PatientPicker } from './patient-picker';
import { PatientRecord, patientProblemText } from './patients-api';

export interface AppointmentSubject {
  readonly state: 'unconfirmed' | 'assigned';
  readonly sequence: number;
  readonly patient: { readonly id: string; readonly fullName: string | null; readonly recordNumber?: string | null } | null;
  readonly canAssign: boolean;
  readonly history: readonly { readonly sequence: number; readonly reason: string | null; readonly assignedAtUtc: string }[];
}

/**
 * Whom the visit is actually for (EDHR-002B). Separate from the record the booking was filed under, which never
 * changes. Recording it is operational: it verifies nobody and unlocks nothing clinical.
 */
@Component({
  selector: 'dc-appointment-subject',
  imports: [PatientPicker],
  template: `
    <section class="subject" aria-labelledby="subject-title">
      <h3 id="subject-title">المريض الفعلي للزيارة</h3>
      @if (subject().patient; as p) {
        <p><bdi class="dc-ltr" dir="ltr">{{ p.recordNumber }}</bdi> — {{ p.fullName }} <span class="dc-hint">(تسجيل إداري، ليس توثيقًا للهوية)</span></p>
      } @else {
        <p class="dc-hint">مسجّل تحت سجل الحجز — المريض الفعلي غير مؤكّد.</p>
      }
      @if (subject().canAssign) {
        @if (!editing()) {
          <button type="button" class="dc-btn dc-btn--secondary" (click)="editing.set(true)">تحديد المريض الفعلي</button>
        } @else {
          <div class="dc-field">
            <label class="dc-label" for="subject-phone">رقم جوال السجل المطلوب</label>
            <input id="subject-phone" class="dc-input dc-ltr" type="tel" autocomplete="off" maxlength="20" [value]="phone()"
              (input)="setPhone($any($event.target).value)" />
          </div>
          <dc-patient-picker name="subject-record" [phone]="phone()" [selectedId]="selected()?.id ?? null" [disabled]="busy()" (picked)="selected.set($event)" />
          <div class="dc-field">
            <label class="dc-label" for="subject-reason">السبب (مطلوب إن لم يكن سجل الحجز؛ بدون تفاصيل طبية)</label>
            <textarea id="subject-reason" class="dc-input" rows="2" maxlength="500" [value]="reason()" (input)="reason.set($any($event.target).value)"></textarea>
          </div>
          @if (needsReason() && !reason().trim()) {
            <p class="dc-hint">هذا سجل غير سجل الحجز: يلزم سبب.</p>
          }
          <button type="button" class="dc-btn dc-btn--primary" [disabled]="busy() || !selected() || (needsReason() && !reason().trim())" (click)="save()">
            حفظ المريض الفعلي
          </button>
          <button type="button" class="dc-btn dc-btn--ghost" [disabled]="busy()" (click)="reset()">تراجع</button>
        }
      }
      @if (error(); as e) {
        <p class="subject__error" role="alert">{{ e }}</p>
      }
    </section>
  `,
  styles: `
    .subject { display: grid; gap: 0.5rem; justify-items: start; }
    .subject__error { color: var(--dc-color-danger, #b3261e); }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AppointmentSubjectSection {
  private readonly http = inject(HttpClient);

  readonly reference = input.required<string>();
  readonly bookingPatientId = input.required<string>();
  readonly subject = input.required<AppointmentSubject>();
  readonly changed = output<void>();

  protected readonly editing = signal(false);
  protected readonly phone = signal('');
  protected readonly selected = signal<PatientRecord | null>(null);
  protected readonly reason = signal('');
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);

  protected needsReason(): boolean {
    const selected = this.selected();
    return !!selected && selected.id !== this.bookingPatientId();
  }

  protected setPhone(value: string): void {
    this.phone.set(value);
    this.selected.set(null);
  }

  protected reset(): void {
    this.editing.set(false);
    this.phone.set('');
    this.selected.set(null);
    this.reason.set('');
    this.error.set(null);
  }

  protected async save(): Promise<void> {
    const selected = this.selected();
    if (!selected || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    try {
      await firstValueFrom(
        this.http.post(`/api/admin/appointments/${this.reference()}/subject`, {
          subjectPatientId: selected.id,
          reason: this.reason().trim() || null,
          expectedSequence: this.subject().sequence,
        }),
      );
      this.reset();
      this.changed.emit();
    } catch (failure) {
      this.error.set(patientProblemText(failure));
    } finally {
      this.busy.set(false);
    }
  }
}
