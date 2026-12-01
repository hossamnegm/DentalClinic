import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, effect, inject, input, output, signal, untracked } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { E164_PATTERN, normalizePhone } from '../../public/booking/booking-api';
import {
  IDENTITY_STATUS_LABEL,
  PATIENT_LOOKUP_URL,
  PatientLookupResponse,
  PatientRecord,
  ageText,
  patientProblemText,
} from './patients-api';

/**
 * Explicit record selection by phone (EDHR-002B): the only lookup there is (no directory, no search by name). Shows
 * record number, name and the age only when known. Choosing a record changes nothing and grants nothing. The phone
 * travels in the request body, never in a URL. Results are dropped as soon as the phone or the revision changes.
 */
@Component({
  selector: 'dc-patient-picker',
  template: `
    <div class="patient-picker">
      <button type="button" class="dc-btn dc-btn--secondary" [disabled]="busy() || disabled()" (click)="search()">
        {{ busy() ? 'جارٍ البحث…' : 'ابحث عن سجلات هذا الرقم' }}
      </button>
      @if (error(); as e) {
        <p class="patient-picker__error" role="alert">{{ e }}</p>
      }
      @if (result(); as r) {
        @if (r.items.length === 0) {
          <p class="dc-hint" role="status">لا يوجد سجل مرتبط بهذا الرقم.</p>
        } @else {
          <fieldset [disabled]="disabled()">
            <legend class="dc-label">سجلات هذا الرقم</legend>
            @for (item of r.items; track item.patient.id) {
              <label class="dc-choice dc-choice--compact">
                <input type="radio" [name]="name()" [checked]="item.patient.id === selectedId()" (change)="picked.emit(item.patient)" />
                <span class="dc-choice__body">
                  <bdi class="dc-ltr" dir="ltr">{{ item.patient.recordNumber }}</bdi> — {{ item.patient.fullName }}
                  <span class="dc-hint">
                    ({{ age(item.patient) }}، {{ statusLabel[item.patient.identityStatus] }}،
                    {{ item.onlineSelfService ? 'هذا الرقم يدير حجوزاته' : 'هذا الرقم لا يدير حجوزاته عبر الإنترنت' }})
                  </span>
                </span>
              </label>
            }
          </fieldset>
          @if (r.truncated) {
            <p class="dc-hint">توجد سجلات أكثر مما يُعرض.</p>
          }
        }
      }
    </div>
  `,
  styles: `
    .patient-picker { display: grid; gap: 0.5rem; justify-items: start; }
    .patient-picker fieldset { display: grid; gap: 0.25rem; border: 0; padding: 0; margin: 0; }
    .patient-picker__error { color: var(--dc-color-danger, #b3261e); }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class PatientPicker {
  private readonly http = inject(HttpClient);
  private request = 0;

  readonly phone = input.required<string>();
  readonly selectedId = input<string | null>(null);
  readonly disabled = input(false);
  /** Raised by the host when records changed: the results shown are then out of date and are dropped. */
  readonly revision = input(0);
  /** Radio group name: unique per use on a page. */
  readonly name = input('patient-record');
  readonly picked = output<PatientRecord>();
  readonly found = output<PatientLookupResponse>();

  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly result = signal<PatientLookupResponse | null>(null);
  protected readonly statusLabel = IDENTITY_STATUS_LABEL;
  protected readonly age = ageText;

  constructor() {
    effect(() => {
      this.phone();
      this.revision();
      untracked(() => {
        this.request++;
        this.busy.set(false);
        this.result.set(null);
        this.error.set(null);
      });
    });
  }

  async search(): Promise<void> {
    const phone = normalizePhone(this.phone().trim());
    if (!E164_PATTERN.test(phone)) {
      this.error.set('اكتب رقم الجوال بالصيغة الدولية أولًا.');
      return;
    }

    const id = ++this.request;
    this.busy.set(true);
    this.error.set(null);
    try {
      const result = await firstValueFrom(this.http.post<PatientLookupResponse>(PATIENT_LOOKUP_URL, { phone }));
      if (id !== this.request) return;
      this.result.set(result);
      this.found.emit(result);
    } catch (failure) {
      if (id === this.request) this.error.set(patientProblemText(failure));
    } finally {
      if (id === this.request) this.busy.set(false);
    }
  }
}
