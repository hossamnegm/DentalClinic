import { HttpClient, HttpHeaders } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { normalizePhone } from '../../public/booking/booking-api';
import { CANDIDATE_RULE_LABEL, DobPrecision, DuplicateCandidate, PatientSex, RECORD_STATUS_LABEL, candidatesOf, newIdempotencyKey } from './directory-api';
import { PATIENTS_URL, patientProblemText } from './patients-api';

/**
 * Standalone registration (EDHR-002C, FR-PAT-02/08): a name and at least one contact; date of birth only when known
 * (unknown stays empty, with exact/estimated precision). Possible duplicates are shown with minimal fields; staff open
 * an existing record or acknowledge exactly these candidates. Nothing is linked or merged automatically, and the new
 * record gets no online self-service (that stays an explicit grant). The idempotency key lives in memory per form.
 */
@Component({
  selector: 'dc-admin-patient-register-page',
  imports: [RouterLink],
  template: `
    <h1>تسجيل مريض جديد</h1>
    <p class="dc-hint">الاسم وجهة اتصال واحدة على الأقل. لا تُدخل تاريخ ميلاد غير معروف ولا تخمّنه.</p>
    <form class="register" novalidate (submit)="submit($event)">
      <label class="dc-label" for="reg-name">الاسم الكامل</label>
      <input id="reg-name" class="dc-input" maxlength="100" autocomplete="off" [value]="name()" (input)="edit(name, $any($event.target).value)" />
      <label class="dc-label" for="reg-phone">رقم الجوال (بالصيغة الدولية)</label>
      <input id="reg-phone" class="dc-input dc-ltr" type="tel" maxlength="20" autocomplete="off" [value]="phone()" (input)="edit(phone, $any($event.target).value)" />
      <label class="dc-label" for="reg-email">البريد الإلكتروني (اختياري، لا يُرسل إليه شيء)</label>
      <input id="reg-email" class="dc-input dc-ltr" type="email" maxlength="254" autocomplete="off" [value]="email()" (input)="edit(email, $any($event.target).value)" />
      <label class="dc-label" for="reg-dob">تاريخ الميلاد (اختياري)</label>
      <input id="reg-dob" class="dc-input dc-ltr" type="date" [value]="dob()" (input)="edit(dob, $any($event.target).value)" />
      @if (dob()) {
        <fieldset>
          <legend class="dc-label">دقة تاريخ الميلاد</legend>
          <label><input type="radio" name="precision" value="exact" [checked]="precision() === 'exact'" (change)="edit(precision, 'exact')" /> دقيق</label>
          <label><input type="radio" name="precision" value="estimated" [checked]="precision() === 'estimated'" (change)="edit(precision, 'estimated')" /> تقريبي</label>
        </fieldset>
      }
      <label class="dc-label" for="reg-sex">الجنس (اختياري)</label>
      <select id="reg-sex" class="dc-input" [value]="sex()" (change)="edit(sex, $any($event.target).value)">
        <option value="">غير مسجّل</option><option value="male">ذكر</option><option value="female">أنثى</option>
      </select>
      <label class="dc-label" for="reg-address">العنوان (اختياري)</label>
      <textarea id="reg-address" class="dc-input" rows="2" maxlength="300" [value]="address()" (input)="edit(address, $any($event.target).value)"></textarea>

      @if (candidates(); as list) {
        <section class="register__candidates" aria-labelledby="candidates-title">
          <h2 id="candidates-title">سجلات قد تكون للشخص نفسه</h2>
          <ul>
            @for (c of list; track c.id) {
              <li>
                <a [routerLink]="['/admin/patients/record', c.id]"><bdi class="dc-ltr" dir="ltr">{{ c.recordNumber }}</bdi> — {{ c.fullName }}</a>
                <span class="dc-hint">· {{ statusLabel[c.recordStatus] }} · {{ ruleText(c) }}</span>
              </li>
            }
          </ul>
          <label><input type="checkbox" [checked]="acknowledged()" (change)="acknowledged.set($any($event.target).checked)" />
            راجعتُ هذه السجلات، والمريض شخص مختلف</label>
        </section>
      }
      <button type="submit" class="dc-btn dc-btn--primary" [disabled]="busy() || (candidates() !== null && !acknowledged())">تسجيل</button>
      <a class="dc-btn dc-btn--ghost" routerLink="/admin/patients/directory">تراجع</a>
    </form>
    @if (error(); as e) {
      <p class="register__error" role="alert">{{ e }}</p>
    }
  `,
  styles: `
    :host { display: grid; gap: 0.75rem; justify-items: start; }
    .register, .register__candidates { display: grid; gap: 0.5rem; justify-items: start; }
    .register__error { color: var(--dc-color-danger, #b3261e); }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminPatientRegisterPage {
  private readonly http = inject(HttpClient);
  private readonly router = inject(Router);
  private key = newIdempotencyKey();

  protected readonly name = signal('');
  protected readonly phone = signal('');
  protected readonly email = signal('');
  protected readonly dob = signal('');
  protected readonly precision = signal<DobPrecision>('exact');
  protected readonly sex = signal<PatientSex | ''>('');
  protected readonly address = signal('');
  protected readonly candidates = signal<readonly DuplicateCandidate[] | null>(null);
  protected readonly acknowledged = signal(false);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly statusLabel = RECORD_STATUS_LABEL;

  protected ruleText(candidate: DuplicateCandidate): string {
    return candidate.rules.map((r) => CANDIDATE_RULE_LABEL[r]).join('، ');
  }

  /** Any edit makes earlier candidates and the old key meaningless: the server evaluates the new data afresh. */
  protected edit<T>(field: { set(value: T): void }, value: T): void {
    field.set(value);
    this.candidates.set(null);
    this.acknowledged.set(false);
    this.key = newIdempotencyKey();
  }

  protected async submit(event: Event): Promise<void> {
    event.preventDefault();
    if (this.busy()) return;
    const phone = this.phone().trim();
    const body = {
      fullName: this.name().trim(),
      phone: phone ? normalizePhone(phone) : null,
      email: this.email().trim() || null,
      dateOfBirth: this.dob() || null,
      dobPrecision: this.dob() ? this.precision() : null,
      sex: this.sex() || null,
      address: this.address().trim() || null,
      acknowledgedCandidateIds: this.acknowledged() ? (this.candidates() ?? []).map((c) => c.id) : [],
    };
    this.busy.set(true);
    this.error.set(null);
    try {
      const created = await firstValueFrom(
        this.http.post<{ patientId: string }>(PATIENTS_URL, body, { headers: new HttpHeaders({ 'Idempotency-Key': this.key }) }),
      );
      await this.router.navigate(['/admin/patients/record', created.patientId]);
    } catch (failure) {
      const found = candidatesOf(failure);
      if (found) {
        // Exactly these must be acknowledged; a candidate that appeared meanwhile comes back here again.
        this.candidates.set(found.length ? found : null);
        this.acknowledged.set(false);
      }

      this.error.set(patientProblemText(failure));
    } finally {
      this.busy.set(false);
    }
  }
}
