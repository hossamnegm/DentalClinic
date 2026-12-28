import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { E164_PATTERN, normalizePhone } from '../../public/booking/booking-api';
import { AdminAuth } from '../auth/admin-auth';
import { PatientPicker } from './patient-picker';
import { IDENTITY_STATUS_LABEL, PATIENTS_URL, PatientDetail, ageText, isVersionConflict, patientProblemText } from './patients-api';

type Action = 'name' | 'quarantine' | 'change' | 'revoke' | 'reassign';

/**
 * Patient records (EDHR-002B): phone lookup, minimum fields, and narrow administrative actions with a reason and the
 * expected version. Name and contact changes need an explicit in-person confirmation. Nothing here verifies an
 * identity, merges or deletes, and no data is kept in browser storage.
 */
@Component({
  selector: 'dc-admin-patients-page',
  imports: [PatientPicker],
  template: `
    <h1>سجلات المرضى</h1>
    <p class="dc-hint">البحث برقم الجوال فقط. لا شيء هنا يوثّق الهوية أو يفتح بيانات طبية.</p>
    <div class="dc-field">
      <label class="dc-label" for="patients-phone">رقم الجوال</label>
      <input id="patients-phone" class="dc-input dc-ltr" type="tel" autocomplete="off" maxlength="20" [value]="phone()" (input)="setPhone($any($event.target).value)" />
    </div>
    <dc-patient-picker [phone]="phone()" [revision]="revision()" [selectedId]="detail()?.patient?.id ?? null" (picked)="open($event.id)" />

    @if (auth.can('patients.channel.manage')) {
      <button type="button" class="dc-btn dc-btn--ghost" (click)="start('reassign')">انتقل هذا الرقم إلى شخص آخر</button>
    }

    @if (detail(); as d) {
      <section class="patients__record" aria-labelledby="record-title">
        <h2 id="record-title"><bdi class="dc-ltr" dir="ltr">{{ d.patient.recordNumber }}</bdi> — {{ d.patient.fullName }}</h2>
        <p>{{ age(d.patient) }} · {{ statusLabel[d.patient.identityStatus] }}</p>
        <ul>
          @for (p of d.phones; track p.phone) {
            <li>
              <bdi class="dc-ltr" dir="ltr">{{ p.phone }}</bdi>
              <span class="dc-hint">
                {{ p.isPrimaryContact ? 'جهة الاتصال الأساسية' : p.isContact ? 'جهة اتصال' : '' }}
                {{ p.onlineSelfService ? '· يدير الحجوزات عبر الإنترنت' : '· لا يدير الحجوزات' }}
              </span>
            </li>
          } @empty {
            <li class="dc-hint">لا يوجد رقم حالي. لن تُرسل رسائل حتى يُضاف رقم.</li>
          }
        </ul>
        @if (auth.can('patients.identity.verify') && (d.patient.identityStatus !== 'verified' || auth.can('patients.identity.attest'))) {
          <button type="button" class="dc-btn dc-btn--secondary" (click)="start('name')">تصحيح الاسم</button>
          @if (d.patient.identityStatus !== 'quarantined') {
            <button type="button" class="dc-btn dc-btn--secondary" (click)="start('quarantine')">عزل السجل للمراجعة</button>
          }
        }
        @if (auth.can('patients.channel.manage')) {
          <button type="button" class="dc-btn dc-btn--secondary" (click)="start('change')">تغيير رقم الجوال</button>
          <button type="button" class="dc-btn dc-btn--secondary" (click)="start('revoke')">إلغاء رقم</button>
        }
      </section>
    }

    @if (action(); as a) {
      <form class="patients__action" novalidate (submit)="submit($event)">
        @if (a === 'name') {
          <p class="dc-notice">تصحيح إداري فقط. أول تصحيح يُغلق نهائيًا إمكانية الرجوع إلى الإصدار السابق من النظام.</p>
          <label class="dc-label" for="new-name">الاسم الصحيح</label>
          <input id="new-name" class="dc-input" maxlength="100" autocomplete="off" [value]="newName()" (input)="newName.set($any($event.target).value)" />
        }
        @if (a === 'change') {
          <label class="dc-label" for="old-phone">الرقم الحالي المراد استبداله (اتركه فارغًا لإضافة رقم)</label>
          <input id="old-phone" class="dc-input dc-ltr" type="tel" maxlength="20" [value]="oldPhone()" (input)="oldPhone.set($any($event.target).value)" />
          <label class="dc-label" for="new-phone">الرقم الجديد</label>
          <input id="new-phone" class="dc-input dc-ltr" type="tel" maxlength="20" [value]="newPhone()" (input)="newPhone.set($any($event.target).value)" />
          @let kept = survivingPhones();
          @if (kept.length) {
            <div class="dc-notice patients__kept">
              <span>أرقام ستبقى تدير حجوزات هذا السجل بعد التغيير (إن لم تستبدل رقمًا منها فإبقاؤها يحتاج تأكيدًا وسببًا):</span>
              <ul>
                @for (number of kept; track number) {
                  <li><bdi class="dc-ltr" dir="ltr">{{ number }}</bdi></li>
                }
              </ul>
            </div>
          }
          <label><input type="checkbox" [checked]="keepOld()" (change)="keepOld.set($any($event.target).checked)" /> إبقاء الأرقام الحالية قادرة على إدارة الحجوزات (استثناء)</label>
          @if (keepOld()) {
            <label class="dc-label" for="keep-reason">سبب الإبقاء</label>
            <input id="keep-reason" class="dc-input" maxlength="500" [value]="keepReason()" (input)="keepReason.set($any($event.target).value)" />
          }
        }
        @if (a === 'revoke') {
          <label class="dc-label" for="revoke-phone">الرقم المراد إلغاؤه</label>
          <input id="revoke-phone" class="dc-input dc-ltr" type="tel" maxlength="20" [value]="oldPhone()" (input)="oldPhone.set($any($event.target).value)" />
        }
        @if (a === 'reassign') {
          <p class="dc-notice">سيُلغى الرقم <bdi class="dc-ltr" dir="ltr">{{ phone() }}</bdi> من كل السجلات، ويحصل صاحبه الجديد على سجل جديد.</p>
        }
        <label class="dc-label" for="action-reason">السبب (إداري، بدون تفاصيل طبية)</label>
        <textarea id="action-reason" class="dc-input" rows="2" maxlength="500" [value]="reason()" (input)="reason.set($any($event.target).value)"></textarea>
        @if (a !== 'quarantine') {
          <label><input type="checkbox" [checked]="confirmed()" (change)="confirmed.set($any($event.target).checked)" /> تأكّدتُ حضوريًا من السجل المقصود ومن التغيير</label>
        }
        <button type="submit" class="dc-btn dc-btn--primary" [disabled]="busy() || !reason().trim() || (a !== 'quarantine' && !confirmed())">حفظ</button>
        <button type="button" class="dc-btn dc-btn--ghost" [disabled]="busy()" (click)="action.set(null)">تراجع</button>
      </form>
    }
    @if (notice(); as n) {
      <p role="status">{{ n }}</p>
    }
    @if (error(); as e) {
      <p class="patients__error" role="alert">{{ e }}</p>
    }
  `,
  styles: `
    :host { display: grid; gap: 0.75rem; justify-items: start; }
    .patients__record, .patients__action { display: grid; gap: 0.5rem; justify-items: start; }
    .patients__error { color: var(--dc-color-danger, #b3261e); }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminPatientsPage {
  private readonly http = inject(HttpClient);
  protected readonly auth = inject(AdminAuth);
  private request = 0;

  /** Raised when records changed, so the phone lookup never keeps showing what is no longer true. */
  protected readonly revision = signal(0);
  protected readonly phone = signal('');
  protected readonly detail = signal<PatientDetail | null>(null);
  protected readonly action = signal<Action | null>(null);
  protected readonly newName = signal('');
  protected readonly oldPhone = signal('');
  protected readonly newPhone = signal('');
  protected readonly keepOld = signal(false);
  protected readonly keepReason = signal('');
  protected readonly reason = signal('');
  protected readonly confirmed = signal(false);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly notice = signal<string | null>(null);
  protected readonly statusLabel = IDENTITY_STATUS_LABEL;
  protected readonly age = ageText;

  protected setPhone(value: string): void {
    this.phone.set(value);
    this.request++;
    this.detail.set(null);
    this.action.set(null);
  }

  protected async open(id: string): Promise<void> {
    const request = ++this.request;
    this.action.set(null);
    this.error.set(null);
    this.detail.set(null);
    try {
      const detail = await firstValueFrom(this.http.get<PatientDetail>(`${PATIENTS_URL}/${id}`));
      if (request === this.request) this.detail.set(detail);
    } catch (failure) {
      if (request === this.request) this.error.set(patientProblemText(failure));
    }
  }

  /**
   * The numbers that manage this record's bookings now and would still do so after the change being typed: every granted
   * number except the new one, and except the old one unless it is kept. Staff see them before they confirm.
   */
  protected survivingPhones(): readonly string[] {
    const replaced = this.keepOld() ? '' : normalizePhone(this.oldPhone().trim());
    const added = normalizePhone(this.newPhone().trim());
    return (this.detail()?.phones ?? [])
      .filter((p) => p.onlineSelfService && p.phone !== replaced && p.phone !== added)
      .map((p) => p.phone);
  }

  protected start(action: Action): void {
    this.action.set(action);
    this.newName.set('');
    this.oldPhone.set('');
    this.newPhone.set('');
    this.keepOld.set(false);
    this.keepReason.set('');
    this.reason.set('');
    this.confirmed.set(false);
    this.error.set(null);
    this.notice.set(null);
  }

  protected async submit(event: Event): Promise<void> {
    event.preventDefault();
    const action = this.action();
    const record = this.detail()?.patient;
    if (!action || this.busy() || (action !== 'reassign' && !record)) return;
    const reason = this.reason().trim();
    const version = record?.version;
    const optionalPhone = (value: string) => (value.trim() ? normalizePhone(value.trim()) : null);
    const phone = normalizePhone(this.phone().trim());
    if (action === 'reassign' && !E164_PATTERN.test(phone)) {
      this.error.set('اكتب رقم الجوال بالصيغة الدولية أولًا.');
      return;
    }

    const confirmedInPerson = this.confirmed();
    const [path, body] = {
      name: [`${record?.id}/name-correction`, { newName: this.newName().trim(), reason, expectedVersion: version, confirmedInPerson }],
      quarantine: [`${record?.id}/quarantine`, { reason, expectedVersion: version }],
      change: [
        `${record?.id}/phone-change`,
        {
          oldPhone: optionalPhone(this.oldPhone()),
          newPhone: optionalPhone(this.newPhone()),
          keepOldGrant: this.keepOld(),
          keepOldGrantReason: this.keepOld() ? this.keepReason().trim() : null,
          reason,
          expectedVersion: version,
          confirmedInPerson,
        },
      ],
      revoke: [`${record?.id}/phone-revocation`, { phone: optionalPhone(this.oldPhone()), reason, expectedVersion: version, confirmedInPerson }],
      reassign: ['phone-reassignment', { phone, reason, confirmedInPerson }],
    }[action] as [string, object];

    this.busy.set(true);
    this.error.set(null);
    try {
      await firstValueFrom(this.http.post(`${PATIENTS_URL}/${path}`, body));
      this.action.set(null);
      this.notice.set('تم الحفظ.');
      this.revision.update((n) => n + 1);
      if (record) await this.open(record.id);
    } catch (failure) {
      // Someone else changed the record first: reload it, otherwise every retry would send the same old version.
      if (record && isVersionConflict(failure)) {
        this.revision.update((n) => n + 1);
        await this.open(record.id);
      }

      this.error.set(patientProblemText(failure));
    } finally {
      this.busy.set(false);
    }
  }
}
