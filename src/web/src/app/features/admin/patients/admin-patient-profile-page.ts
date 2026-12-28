import { DatePipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, ChangeDetectorRef, Component, DestroyRef, ElementRef, inject, signal } from '@angular/core';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { normalizePhone } from '../../public/booking/booking-api';
import { AdminAuth } from '../auth/admin-auth';
import {
  AppointmentSummary,
  DIRECTORY_SEARCH_URL,
  DirectoryPage,
  DobPrecision,
  MERGES_URL,
  PATIENT_SUMMARIES_URL,
  PatientProfile,
  PatientSex,
  RECORD_STATUS_LABEL,
  RELATIONSHIP_LABEL,
  REVISION_ACTION_LABEL,
  RelationshipKind,
  Revision,
  SEX_LABEL,
  profileAgeText,
} from './directory-api';
import { IDENTITY_STATUS_LABEL, PATIENTS_URL, isVersionConflict, patientProblemText } from './patients-api';
import { PatientConfirmationPanel } from './patient-confirmation-panel';

/** Booking's per-call limit for patient summaries. */
const SUMMARY_BATCH = 50;

type Action = 'demographics' | 'contact' | 'end-contact' | 'relationship' | 'end-relationship' | 'archive' | 'reactivate' | 'reverse';

/**
 * Patient profile (EDHR-002C, FR-PAT-03/04/06/07/10): nonclinical demographics, contacts, family/emergency links,
 * archive state, merge cluster and history. Every change sends the loaded version and reloads on a conflict. Booking
 * summaries come from one batched call and show "unavailable" (never "none") when it fails. V-2 confirmation is a
 * separate permission-gated panel; this page contains no clinical data or guardian authority.
 */
@Component({
  selector: 'dc-admin-patient-profile-page',
  imports: [RouterLink, DatePipe, PatientConfirmationPanel],
  template: `
    @if (profile(); as p) {
      <h1><bdi class="dc-ltr" dir="ltr">{{ p.patient.recordNumber }}</bdi> — {{ p.patient.fullName }}</h1>
      @if (p.recordStatus === 'merged') {
        <p class="dc-notice" role="note">
          دُمج هذا السجل في السجل
          <a [routerLink]="['/admin/patients/record', p.canonicalPatientId]"><bdi class="dc-ltr" dir="ltr">{{ p.canonicalRecordNumber }}</bdi></a>.
          لا يُعدّل ولا يُضاف إليه شيء؛ تبقى مواعيده وسجلاته السابقة كما هي.
        </p>
      }
      <p>{{ ageText(p) }} · {{ recordLabel[p.recordStatus] }} · {{ identityLabel[p.patient.identityStatus] }}</p>
      <dl class="profile__fields">
        <dt>تاريخ الميلاد</dt>
        <dd><bdi dir="ltr">{{ p.dateOfBirth ?? 'غير معروف' }}</bdi>{{ p.dobPrecision === 'estimated' ? ' (تقريبي)' : '' }}</dd>
        <dt>الجنس</dt>
        <dd>{{ p.sex ? sexLabel[p.sex] : 'غير مسجّل' }}</dd>
        <dt>البريد الإلكتروني</dt>
        <dd>@if (p.email) { <bdi class="dc-ltr" dir="ltr">{{ p.email }}</bdi> } @else { — }</dd>
        <dt>العنوان</dt>
        <dd>{{ p.address ?? '—' }}</dd>
      </dl>

      <dc-patient-confirmation-panel [profile]="p" (updated)="refreshProfile()" (editDemographics)="editConfirmationDetails()" />

      <section aria-labelledby="visits-title">
        <h2 id="visits-title">المواعيد</h2>
        @if (!auth.can('appointments.read')) {
          <p class="dc-hint">لا تملك صلاحية عرض المواعيد.</p>
        } @else if (summaryState() === 'unavailable') {
          <p class="dc-hint">ملخص المواعيد غير متاح الآن.</p>
        } @else if (summary(); as s) {
          <p>
            القادمة: {{ s.upcoming }} ·
            الموعد القادم: {{ s.nextAppointmentStartUtc ? (s.nextAppointmentStartUtc | date: 'medium') : 'لا يوجد' }} ·
            آخر زيارة مكتملة: {{ s.lastVisitStartUtc ? (s.lastVisitStartUtc | date: 'medium') : 'لا يوجد' }}
          </p>
        }
      </section>

      <section aria-labelledby="contacts-title">
        <h2 id="contacts-title">أرقام التواصل</h2>
        <ul>
          @for (c of p.contacts; track c.id) {
            <li>
              <bdi class="dc-ltr" dir="ltr">{{ c.phone }}</bdi>
              <span class="dc-hint">
                {{ c.endedAtUtc ? '· منتهٍ' : c.isPrimary ? '· الأساسي' : '' }}
                {{ c.onlineSelfService ? '· يدير الحجوزات عبر الإنترنت' : '' }}
              </span>
              @if (canEdit(p) && !c.endedAtUtc) {
                <button type="button" class="dc-btn dc-btn--ghost" (click)="start('end-contact', c.id)">إنهاء هذا الرقم</button>
              }
            </li>
          } @empty {
            <li class="dc-hint">لا توجد أرقام.</li>
          }
        </ul>
        @if (grantOnlyPhones(p); as phones) {
          @if (phones.length) {
            <!-- 002B grants with no active contact: they still manage this record's bookings online. -->
            <p class="dc-notice profile__grant-only" role="note">
              أرقام تدير حجوزات هذا السجل عبر الإنترنت وليست ضمن أرقام التواصل:
              @for (phone of phones; track phone) {
                <bdi class="dc-ltr" dir="ltr">{{ phone }}</bdi>
              }
              — لإيقافها استخدم إلغاء الصلاحية في صفحة سجلات المرضى.
            </p>
          }
        }
        <p class="dc-hint">إضافة رقم لا تمنحه إدارة الحجوزات؛ ذلك إجراء منفصل في صفحة سجلات المرضى.</p>
      </section>

      <section aria-labelledby="relations-title">
        <h2 id="relations-title">الأسرة والطوارئ</h2>
        <p class="dc-hint">الصلات للتواصل فقط: لا تمنح أي صلاحية على الحجوزات أو البيانات، و"ولي الأمر" تسمية بلا صفة قانونية.</p>
        <ul>
          @for (r of p.relationships; track r.id) {
            <li>
              {{ relationLabel[r.kind] }}:
              @if (r.relatedPatientId) {
                <a [routerLink]="['/admin/patients/record', r.relatedPatientId]"><bdi class="dc-ltr" dir="ltr">{{ r.relatedRecordNumber }}</bdi> — {{ r.relatedFullName }}</a>
              } @else {
                {{ r.relatedName }} <bdi class="dc-ltr" dir="ltr">{{ r.relatedPhone }}</bdi>
              }
              <span class="dc-hint">{{ r.endedAtUtc ? '· منتهية' : r.isPrimary ? '· الأساسية' : '' }}</span>
              @if (canEdit(p) && !r.endedAtUtc) {
                <button type="button" class="dc-btn dc-btn--ghost" (click)="start('end-relationship', r.id)">إنهاء الصلة</button>
              }
            </li>
          } @empty {
            <li class="dc-hint">لا توجد صلات.</li>
          }
        </ul>
      </section>

      @if (p.clusterMembers.length) {
        <section aria-labelledby="cluster-title">
          <h2 id="cluster-title">سجلات مدموجة في هذا السجل</h2>
          <ul>
            @for (m of p.clusterMembers; track m.id) {
              <li><a [routerLink]="['/admin/patients/record', m.id]"><bdi class="dc-ltr" dir="ltr">{{ m.recordNumber }}</bdi> — {{ m.fullName }}</a></li>
            }
          </ul>
        </section>
      }
      @if (p.merges.length) {
        <section aria-labelledby="merges-title">
          <h2 id="merges-title">سجل الدمج</h2>
          <ul>
            @for (m of p.merges; track m.id) {
              <li>
                <bdi class="dc-ltr" dir="ltr">{{ m.sourceRecordNumber }}</bdi> ← <bdi class="dc-ltr" dir="ltr">{{ m.targetRecordNumber }}</bdi>
                <span class="dc-hint">· {{ m.mergedAtUtc | date: 'medium' }} {{ m.reversedAtUtc ? '· أُلغي' : '' }}</span>
                @if (m.reversible && auth.can('patients.merge')) {
                  <button type="button" class="dc-btn dc-btn--ghost" (click)="start('reverse', m.id)">إلغاء هذا الدمج</button>
                }
              </li>
            }
          </ul>
        </section>
      }

      <div class="profile__actions">
        @if (canEdit(p)) {
          <button type="button" class="dc-btn dc-btn--secondary" (click)="start('demographics')">تعديل البيانات</button>
          <button type="button" class="dc-btn dc-btn--secondary" (click)="start('contact')">إضافة رقم</button>
          <button type="button" class="dc-btn dc-btn--secondary" (click)="start('relationship')">إضافة صلة</button>
        }
        @if (auth.can('patients.archive') && p.recordStatus === 'active') {
          <button type="button" class="dc-btn dc-btn--secondary" (click)="start('archive')">أرشفة السجل</button>
        }
        @if (auth.can('patients.archive') && p.recordStatus === 'archived') {
          <button type="button" class="dc-btn dc-btn--secondary" (click)="start('reactivate')">إعادة تنشيط السجل</button>
        }
        @if (auth.can('patients.merge') && p.recordStatus !== 'merged') {
          <a class="dc-btn dc-btn--secondary" routerLink="/admin/patients/merge" [queryParams]="{ source: p.patient.id }">دمج هذا السجل في سجل آخر</a>
        }
        @if (auth.can('patients.write')) {
          <button type="button" class="dc-btn dc-btn--ghost" (click)="loadRevisions()">سجل التعديلات</button>
        }
      </div>

      @if (action(); as a) {
        <form class="profile__form" novalidate (submit)="submit($event)">
          @if (a === 'demographics') {
            <label class="dc-label" for="edit-dob">تاريخ الميلاد (اتركه فارغًا إن لم يكن معروفًا)</label>
            <input id="edit-dob" class="dc-input dc-ltr" type="date" [disabled]="p.patient.identityStatus === 'verified'" [value]="dob()" (input)="dob.set($any($event.target).value)" />
            @if (dob()) {
              <label class="dc-label" for="edit-precision">الدقة</label>
              <select id="edit-precision" class="dc-input" [disabled]="p.patient.identityStatus === 'verified'" [value]="precision()" (change)="precision.set($any($event.target).value)">
                <option value="exact">دقيق</option>
                <option value="estimated">تقريبي</option>
              </select>
            }
            <label class="dc-label" for="edit-sex">الجنس (اختياري)</label>
            <select id="edit-sex" class="dc-input" [disabled]="p.patient.identityStatus === 'verified'" [value]="sex()" (change)="sex.set($any($event.target).value)">
              <option value="">غير مسجّل</option><option value="male">ذكر</option><option value="female">أنثى</option>
            </select>
            @if (p.patient.identityStatus === 'verified') {
              <p class="dc-hint">الاسم وتاريخ الميلاد والجنس مؤكدة؛ تصحيحها إجراء منفصل للطبيب أو مدير العيادة من لوحة تأكيد بيانات المريض.</p>
            }
            <label class="dc-label" for="edit-email">البريد الإلكتروني</label>
            <input id="edit-email" class="dc-input dc-ltr" type="email" maxlength="254" [value]="email()" (input)="email.set($any($event.target).value)" />
            <label class="dc-label" for="edit-address">العنوان</label>
            <textarea id="edit-address" class="dc-input" rows="2" maxlength="300" [value]="address()" (input)="address.set($any($event.target).value)"></textarea>
          }
          @if (a === 'contact') {
            <label class="dc-label" for="contact-phone">الرقم (بالصيغة الدولية)</label>
            <input id="contact-phone" class="dc-input dc-ltr" type="tel" maxlength="20" [value]="phone()" (input)="phone.set($any($event.target).value)" />
            <label><input type="checkbox" [checked]="primary()" (change)="primary.set($any($event.target).checked)" /> اجعله الرقم الأساسي</label>
          }
          @if (a === 'relationship') {
            <label class="dc-label" for="relation-kind">نوع الصلة</label>
            <select id="relation-kind" class="dc-input" [value]="kind()" (change)="kind.set($any($event.target).value)">
              @for (k of kinds; track k) {
                <option [value]="k">{{ relationLabel[k] }}</option>
              }
            </select>
            <label class="dc-label" for="relation-record">رقم سجل الشخص المرتبط (إن كان مريضًا مسجّلًا)</label>
            <input id="relation-record" class="dc-input dc-ltr" maxlength="20" [value]="relatedRecord()" (input)="relatedRecord.set($any($event.target).value)" />
            @if (!relatedRecord().trim()) {
              <label class="dc-label" for="relation-name">أو الاسم</label>
              <input id="relation-name" class="dc-input" maxlength="100" [value]="relatedName()" (input)="relatedName.set($any($event.target).value)" />
              <label class="dc-label" for="relation-phone">ورقم الجوال</label>
              <input id="relation-phone" class="dc-input dc-ltr" type="tel" maxlength="20" [value]="phone()" (input)="phone.set($any($event.target).value)" />
            }
            <label><input type="checkbox" [checked]="primary()" (change)="primary.set($any($event.target).checked)" /> الصلة الأساسية من هذا النوع</label>
          }
          @if (a === 'archive') {
            <p class="dc-notice">
              الأرشفة تخفي السجل من البحث الافتراضي فقط: لا تحذف شيئًا ولا تلغي أي موعد ولا تلغي إدارة الحجوزات عبر الإنترنت.
              @if (summaryState() === 'unavailable') {
                تعذّر التحقق من المواعيد القادمة.
              } @else if ((summary()?.upcoming ?? 0) > 0) {
                للسجل {{ summary()!.upcoming }} موعد قادم سيبقى قائمًا.
              }
            </p>
          }
          @if (a === 'end-contact' && endingSelfServiceContact(p)) {
            <p class="dc-notice profile__keeps-grant" role="note">
              إنهاء هذا الرقم لا يلغي إدارته للحجوزات عبر الإنترنت. لإيقافها استخدم إلغاء الصلاحية في صفحة سجلات المرضى.
            </p>
          }
          @if (a === 'reverse') {
            <p class="dc-notice">يعيد إلغاء الدمج السجل المدموج إلى حالته السابقة. ما أُضيف إلى السجل الهدف بعد الدمج يبقى عليه ويُعرض للمراجعة.</p>
          }
          <label class="dc-label" for="action-reason">السبب (إداري، بدون تفاصيل طبية){{ reasonRequired() ? '' : ' — اختياري' }}</label>
          <textarea id="action-reason" class="dc-input" rows="2" maxlength="500" [value]="reason()" (input)="reason.set($any($event.target).value)"></textarea>
          <button type="submit" class="dc-btn dc-btn--primary" [disabled]="busy() || (reasonRequired() && !reason().trim())">حفظ</button>
          <button type="button" class="dc-btn dc-btn--ghost" [disabled]="busy()" (click)="action.set(null)">تراجع</button>
        </form>
      }

      @if (revisions(); as list) {
        <section aria-labelledby="history-title">
          <h2 id="history-title">سجل التعديلات</h2>
          <ol>
            @for (r of list; track r.version) {
              <li>{{ revisionLabel[r.action] ?? r.action }} · {{ r.changedAtUtc | date: 'medium' }} {{ r.reason ? '· ' + r.reason : '' }}</li>
            }
          </ol>
        </section>
      }
    } @else if (!error()) {
      <p role="status">جارٍ التحميل…</p>
    }
    @if (notice(); as n) {
      <p role="status">{{ n }}</p>
    }
    @if (error(); as e) {
      <p class="profile__error" role="alert">{{ e }}</p>
    }
  `,
  styles: `
    :host { display: grid; gap: 0.75rem; justify-items: start; }
    .profile__fields { display: grid; grid-template-columns: auto 1fr; gap: 0.25rem 1rem; }
    .profile__actions { display: flex; flex-wrap: wrap; gap: 0.5rem; }
    .profile__form { display: grid; gap: 0.5rem; justify-items: start; }
    .profile__error { color: var(--dc-color-danger, #b3261e); }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminPatientProfilePage {
  private readonly http = inject(HttpClient);
  protected readonly auth = inject(AdminAuth);
  private request = 0;
  private id = '';
  private target = '';

  protected readonly profile = signal<PatientProfile | null>(null);
  protected readonly summary = signal<AppointmentSummary | null>(null);
  protected readonly summaryState = signal<'loading' | 'ok' | 'unavailable'>('loading');
  protected readonly revisions = signal<readonly Revision[] | null>(null);
  protected readonly action = signal<Action | null>(null);
  protected readonly dob = signal('');
  protected readonly precision = signal<DobPrecision>('exact');
  protected readonly sex = signal<PatientSex | ''>('');
  protected readonly email = signal('');
  protected readonly address = signal('');
  protected readonly phone = signal('');
  protected readonly primary = signal(false);
  protected readonly kind = signal<RelationshipKind>('emergency');
  protected readonly relatedRecord = signal('');
  protected readonly relatedName = signal('');
  protected readonly reason = signal('');
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly notice = signal<string | null>(null);
  protected readonly recordLabel = RECORD_STATUS_LABEL;
  protected readonly identityLabel = IDENTITY_STATUS_LABEL;
  protected readonly sexLabel = SEX_LABEL;
  protected readonly relationLabel = RELATIONSHIP_LABEL;
  protected readonly revisionLabel = REVISION_ACTION_LABEL;
  protected readonly kinds = Object.keys(RELATIONSHIP_LABEL) as RelationshipKind[];
  protected readonly ageText = profileAgeText;

  constructor() {
    const subscription = inject(ActivatedRoute).paramMap.subscribe((params) => {
      this.id = params.get('id') ?? '';
      // A different record: nothing of the previous one stays on screen.
      this.profile.set(null);
      this.summary.set(null);
      this.action.set(null);
      this.revisions.set(null);
      this.notice.set(null);
      void this.load();
    });
    inject(DestroyRef).onDestroy(() => { ++this.request; subscription.unsubscribe(); });
  }

  protected canEdit(p: PatientProfile): boolean {
    return this.auth.can('patients.write') && p.recordStatus !== 'merged';
  }

  /** Self-service numbers (002B grants) that no active contact shows: ending a contact never revokes its grant. */
  protected grantOnlyPhones(p: PatientProfile): readonly string[] {
    const listed = new Set(p.contacts.filter((c) => !c.endedAtUtc).map((c) => c.phone));
    return p.selfServicePhones.filter((phone) => !listed.has(phone));
  }

  protected endingSelfServiceContact(p: PatientProfile): boolean {
    return p.contacts.some((c) => c.id === this.target && c.onlineSelfService);
  }

  protected reasonRequired(): boolean {
    const a = this.action();
    return a === 'end-contact' || a === 'end-relationship' || a === 'archive' || a === 'reactivate' || a === 'reverse';
  }

  protected start(action: Action, target = ''): void {
    const p = this.profile();
    this.action.set(action);
    this.target = target;
    this.dob.set(p?.dateOfBirth ?? '');
    this.precision.set(p?.dobPrecision ?? 'exact');
    this.sex.set(p?.sex ?? '');
    this.email.set(p?.email ?? '');
    this.address.set(p?.address ?? '');
    this.phone.set('');
    this.primary.set(false);
    this.kind.set('emergency');
    this.relatedRecord.set('');
    this.relatedName.set('');
    this.reason.set('');
    this.error.set(null);
    this.notice.set(null);
  }

  protected async loadRevisions(): Promise<void> {
    try {
      this.revisions.set(await firstValueFrom(this.http.get<Revision[]>(`${PATIENTS_URL}/${this.id}/revisions`)));
    } catch (failure) {
      this.error.set(patientProblemText(failure));
    }
  }

  protected async submit(event: Event): Promise<void> {
    event.preventDefault();
    const action = this.action();
    const p = this.profile();
    if (!action || !p || this.busy()) return;
    const expectedVersion = p.patient.version;
    const reason = this.reason().trim() || null;
    const base = `${PATIENTS_URL}/${p.patient.id}`;
    this.busy.set(true);
    this.error.set(null);
    try {
      switch (action) {
        case 'demographics':
          await firstValueFrom(this.http.put(`${base}/demographics`, {
            dateOfBirth: p.patient.identityStatus === 'verified' ? p.dateOfBirth : this.dob() || null,
            dobPrecision: p.patient.identityStatus === 'verified' ? p.dobPrecision : this.dob() ? this.precision() : null,
            sex: p.patient.identityStatus === 'verified' ? p.sex : this.sex() || null,
            clearSex: p.patient.identityStatus !== 'verified' && !this.sex(),
            email: this.email().trim() || null,
            address: this.address().trim() || null,
            reason,
            expectedVersion,
          }));
          break;
        case 'contact':
          await firstValueFrom(this.http.post(`${base}/contacts`, { phone: normalizePhone(this.phone().trim()), makePrimary: this.primary(), reason, expectedVersion }));
          break;
        case 'end-contact':
          await firstValueFrom(this.http.post(`${base}/contacts/${this.target}/end`, { reason, expectedVersion }));
          break;
        case 'relationship': {
          const party = await this.relatedParty();
          if (!party) {
            this.error.set('لا يوجد سجل بهذا الرقم.');
            return;
          }

          await firstValueFrom(this.http.post(`${base}/relationships`, { ...party, kind: this.kind(), isPrimary: this.primary(), reason, expectedVersion }));
          break;
        }
        case 'end-relationship':
          await firstValueFrom(this.http.post(`${base}/relationships/${this.target}/end`, { reason, expectedVersion }));
          break;
        case 'archive':
        case 'reactivate':
          await firstValueFrom(this.http.post(`${base}/${action}`, { reason, expectedVersion }));
          break;
        case 'reverse':
          await firstValueFrom(this.http.post(`${MERGES_URL}/${this.target}/reversal`, { reason, expectedTargetVersion: expectedVersion }));
          break;
      }

      this.action.set(null);
      this.notice.set('تم الحفظ.');
      await this.load();
    } catch (failure) {
      if (isVersionConflict(failure)) await this.load();
      this.error.set(patientProblemText(failure));
    } finally {
      this.busy.set(false);
    }
  }

  /** A related registered patient is chosen by exact record number (one bounded, audited search), else name + phone. */
  private async relatedParty(): Promise<object | null> {
    const number = this.relatedRecord().trim();
    if (!number) return { relatedName: this.relatedName().trim(), relatedPhone: normalizePhone(this.phone().trim()) };
    const page = await firstValueFrom(this.http.post<DirectoryPage>(DIRECTORY_SEARCH_URL, { query: number, status: 'all' }));
    const found = page.matchedBy === 'record_number' ? page.items[0] : undefined;
    return found ? { relatedPatientId: found.id } : null;
  }

  protected refreshProfile(): void { void this.load(); }

  private readonly cdr = inject(ChangeDetectorRef);
  private readonly element = inject<ElementRef<HTMLElement>>(ElementRef);

  protected editConfirmationDetails(): void {
    this.start('demographics');
    this.cdr.detectChanges();
    this.element.nativeElement.querySelector<HTMLInputElement>('#edit-dob')?.focus();
  }

  private async load(): Promise<void> {
    const request = ++this.request;
    this.error.set(null);
    try {
      const profile = await firstValueFrom(this.http.get<PatientProfile>(`${PATIENTS_URL}/${this.id}/profile`));
      if (request !== this.request) return;
      this.profile.set(profile);
      await this.loadSummary(profile, request);
    } catch (failure) {
      if (request === this.request) {
        this.profile.set(null);
        this.error.set(patientProblemText(failure));
      }
    }
  }

  private async loadSummary(profile: PatientProfile, request: number): Promise<void> {
    this.summary.set(null);
    if (!this.auth.can('appointments.read')) return;
    this.summaryState.set('loading');
    try {
      // Every record of the cluster, in batches of Booking's per-call limit; one failed batch makes it all unavailable.
      const ids = [profile.patient.id, ...profile.clusterMembers.map((m) => m.id)];
      const batches: string[][] = [];
      for (let i = 0; i < ids.length; i += SUMMARY_BATCH) batches.push(ids.slice(i, i + SUMMARY_BATCH));
      const responses = await Promise.all(
        batches.map((patientIds) => firstValueFrom(this.http.post<{ items: AppointmentSummary[] }>(PATIENT_SUMMARIES_URL, { patientIds }))),
      );
      if (request !== this.request) return;
      const items = responses.flatMap((r) => r.items);
      const latest = (values: (string | null)[], pick: (a: string, b: string) => string) =>
        values.filter((v): v is string => v !== null).reduce<string | null>((acc, v) => (acc === null ? v : pick(acc, v)), null);
      this.summary.set({
        patientId: profile.patient.id,
        appointments: items.reduce((n, i) => n + i.appointments, 0),
        upcoming: items.reduce((n, i) => n + i.upcoming, 0),
        lastVisitStartUtc: latest(items.map((i) => i.lastVisitStartUtc), (a, b) => (a > b ? a : b)),
        nextAppointmentStartUtc: latest(items.map((i) => i.nextAppointmentStartUtc), (a, b) => (a < b ? a : b)),
        latestCreatedAtUtc: latest(items.map((i) => i.latestCreatedAtUtc), (a, b) => (a > b ? a : b)),
      });
      this.summaryState.set('ok');
    } catch {
      if (request === this.request) this.summaryState.set('unavailable');
    }
  }
}
