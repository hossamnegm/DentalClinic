import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { DIRECTORY_SEARCH_URL, DirectoryPage, MERGES_URL, MERGE_PREVIEW_URL, MergePreview, MergeSide, RECORD_STATUS_LABEL, SEX_LABEL, profileAgeText } from './directory-api';
import { IDENTITY_STATUS_LABEL, isVersionConflict, patientProblemText } from './patients-api';

const WARNING_TEXT: Record<string, string> = {
  source_archived: 'السجل المصدر مؤرشف.',
  target_archived: 'السجل الهدف مؤرشف.',
  source_provisional: 'السجل المصدر مؤقت.',
  target_provisional: 'السجل الهدف مؤقت.',
  source_quarantined: 'السجل المصدر معزول للمراجعة.',
  target_quarantined: 'السجل الهدف معزول للمراجعة.',
};

/**
 * Controlled merge (EDHR-002C, FR-PAT-09; doctor only, OD-AUTH-05): choose the target by exact record number, compare
 * both records side by side, confirm, give a reason. The merge moves no appointment or history row and copies no phone
 * access; it only points the source (and its cluster) at the target. The latest merge can be reversed from the profile.
 */
@Component({
  selector: 'dc-admin-patient-merge-page',
  imports: [RouterLink],
  template: `
    <h1>دمج سجلين</h1>
    <p class="dc-hint">لا يُنقل أي موعد أو سجل، ولا تُنسخ صلاحية إدارة الحجوزات. يمكن إلغاء آخر دمج لاحقًا.</p>
    <form class="merge__pick" novalidate (submit)="preview($event)">
      <label class="dc-label" for="merge-target">رقم سجل الهدف (السجل الذي يبقى)</label>
      <input id="merge-target" class="dc-input dc-ltr" maxlength="20" autocomplete="off" [value]="targetNumber()" (input)="targetNumber.set($any($event.target).value); data.set(null)" />
      <button type="submit" class="dc-btn dc-btn--secondary" [disabled]="busy() || !targetNumber().trim()">قارن</button>
    </form>

    @if (data(); as d) {
      <div class="merge__compare">
        @for (side of [d.source, d.target]; track side.profile.patient.id; let first = $first) {
          <section [attr.aria-labelledby]="'merge-side-' + $index">
            <h2 [id]="'merge-side-' + $index">{{ first ? 'المصدر (سيُدمج)' : 'الهدف (يبقى)' }}</h2>
            <p><bdi class="dc-ltr" dir="ltr">{{ side.profile.patient.recordNumber }}</bdi> — {{ side.profile.patient.fullName }}</p>
            <p class="dc-hint">{{ ageText(side.profile) }} · {{ recordLabel[side.profile.recordStatus] }} · {{ identityLabel[side.profile.patient.identityStatus] }}</p>
            <p class="dc-hint">تاريخ الميلاد: <bdi dir="ltr">{{ side.profile.dateOfBirth ?? 'غير معروف' }}</bdi>{{ side.profile.dobPrecision === 'estimated' ? ' (تقريبي)' : '' }}</p>
            <p class="dc-hint">الجنس: {{ side.profile.sex ? sexLabel[side.profile.sex] : 'غير مسجّل' }}</p>
            <p class="dc-hint">
              الأرقام:
              @for (c of activeContacts(side); track c) {
                <bdi class="dc-ltr" dir="ltr">{{ c }}</bdi>
              } @empty { — }
            </p>
            <p class="dc-hint">{{ appointmentsText(side) }}</p>
            <p class="dc-hint">سجلات مدموجة فيه: {{ side.clusterIds.length - 1 }}</p>
          </section>
        }
      </div>
      <p class="dc-notice">الدمج لا يؤكد بيانات المريض ولا ينقل التأكيد من سجل إلى آخر. اختلاف البيانات المؤكدة قد يمنع الدمج.</p>
      @for (w of d.warnings; track w) {
        <p class="dc-notice">{{ warningText[w] ?? w }}</p>
      }
      <form class="merge__confirm" novalidate (submit)="merge($event)">
        <label><input type="checkbox" [checked]="confirmed()" (change)="confirmed.set($any($event.target).checked)" /> قارنتُ السجلين وهما للشخص نفسه</label>
        <label class="dc-label" for="merge-reason">السبب (إداري، بدون تفاصيل طبية)</label>
        <textarea id="merge-reason" class="dc-input" rows="2" maxlength="500" [value]="reason()" (input)="reason.set($any($event.target).value)"></textarea>
        <button type="submit" class="dc-btn dc-btn--primary" [disabled]="busy() || !confirmed() || !reason().trim()">دمج</button>
      </form>
    }
    <a class="dc-btn dc-btn--ghost" [routerLink]="['/admin/patients/record', sourceId]">تراجع</a>
    @if (error(); as e) {
      <p class="merge__error" role="alert">{{ e }}</p>
    }
  `,
  styles: `
    :host { display: grid; gap: 0.75rem; justify-items: start; }
    .merge__pick, .merge__confirm { display: grid; gap: 0.5rem; justify-items: start; }
    .merge__compare { display: grid; gap: 1rem; grid-template-columns: repeat(auto-fit, minmax(16rem, 1fr)); width: 100%; }
    .merge__error { color: var(--dc-color-danger, #b3261e); }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminPatientMergePage {
  private readonly http = inject(HttpClient);
  private readonly router = inject(Router);
  protected readonly sourceId = inject(ActivatedRoute).snapshot.queryParamMap.get('source') ?? '';

  protected readonly targetNumber = signal('');
  protected readonly data = signal<MergePreview | null>(null);
  protected readonly confirmed = signal(false);
  protected readonly reason = signal('');
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly recordLabel = RECORD_STATUS_LABEL;
  protected readonly identityLabel = IDENTITY_STATUS_LABEL;
  protected readonly sexLabel = SEX_LABEL;
  protected readonly warningText = WARNING_TEXT;
  protected readonly ageText = profileAgeText;

  protected activeContacts(side: MergeSide): string[] {
    return side.profile.contacts.filter((c) => !c.endedAtUtc).map((c) => c.phone);
  }

  protected appointmentsText(side: MergeSide): string {
    return side.appointments === null
      ? 'ملخص المواعيد غير متاح الآن.'
      : `المواعيد: ${side.appointments.appointments} (القادمة ${side.appointments.upcoming})`;
  }

  protected async preview(event: Event): Promise<void> {
    event.preventDefault();
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.data.set(null);
    this.confirmed.set(false);
    try {
      const page = await firstValueFrom(this.http.post<DirectoryPage>(DIRECTORY_SEARCH_URL, { query: this.targetNumber().trim(), status: 'all' }));
      const target = page.matchedBy === 'record_number' ? page.items[0] : undefined;
      if (!target) {
        this.error.set('اكتب رقم سجل موجودًا (مثل P-0000013).');
        return;
      }

      this.data.set(await firstValueFrom(this.http.post<MergePreview>(MERGE_PREVIEW_URL, { sourceId: this.sourceId, targetId: target.id })));
    } catch (failure) {
      this.error.set(patientProblemText(failure));
    } finally {
      this.busy.set(false);
    }
  }

  protected async merge(event: Event): Promise<void> {
    event.preventDefault();
    const d = this.data();
    if (!d || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    try {
      await firstValueFrom(this.http.post(MERGES_URL, {
        sourceId: d.source.profile.patient.id,
        targetId: d.target.profile.patient.id,
        expectedSourceVersion: d.source.profile.patient.version,
        expectedTargetVersion: d.target.profile.patient.version,
        reason: this.reason().trim(),
        comparisonConfirmed: this.confirmed(),
      }));
      await this.router.navigate(['/admin/patients/record', d.target.profile.patient.id]);
    } catch (failure) {
      // A record changed after the comparison: compare again before anything is merged.
      if (isVersionConflict(failure)) this.data.set(null);
      this.error.set(patientProblemText(failure));
    } finally {
      this.busy.set(false);
    }
  }
}
