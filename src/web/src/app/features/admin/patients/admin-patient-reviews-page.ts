import { HttpClient, httpResource } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import {
  IDENTITY_STATUS_LABEL,
  REVIEW_CASES_URL,
  REVIEW_KIND_LABEL,
  ReviewCase,
  ReviewCasePage,
  ageText,
  isVersionConflict,
  patientProblemText,
} from './patients-api';

const RESOLUTIONS = [
  { value: 'reviewed', label: 'تمت المراجعة' },
  { value: 'name_corrected', label: 'صُحّح الاسم' },
  { value: 'record_quarantined', label: 'عُزل السجل' },
  { value: 'separate_records', label: 'سُجّل الأشخاص في سجلات منفصلة' },
] as const;

/**
 * The review queue (owned by reception, OD-ID-06). A case only flags something to look at. Closing it records the
 * decision and a reason; it changes no record, booking or grant and verifies nobody.
 */
@Component({
  selector: 'dc-admin-patient-reviews-page',
  template: `
    <h1>مراجعة سجلات المرضى</h1>
    <p class="dc-hint">إغلاق الحالة لا يغيّر أي سجل ولا يوثّق هوية. نفّذ أي تصحيح من صفحة سجلات المرضى.</p>
    @if (cases.isLoading()) {
      <p role="status">جارٍ التحميل…</p>
    } @else if (cases.error()) {
      <p class="reviews__error" role="alert">تعذّر تحميل قائمة المراجعة.</p>
      <button type="button" class="dc-btn dc-btn--secondary" (click)="cases.reload()">إعادة المحاولة</button>
    } @else if (cases.hasValue()) {
      <ul class="reviews">
        @for (item of cases.value().items; track item.id) {
          <li>
            <strong>{{ kindLabel[item.kind] }}</strong>
            <span>
              <bdi class="dc-ltr" dir="ltr">{{ item.patient.recordNumber }}</bdi> — {{ item.patient.fullName }}
              ({{ age(item.patient) }}، {{ statusLabel[item.patient.identityStatus] }})
            </span>
            @if (item.declaredName) { <span>الاسم المكتوب عند الحجز: {{ item.declaredName }}</span> }
            @if (item.phone) { <span>الرقم: <bdi class="dc-ltr" dir="ltr">{{ item.phone }}</bdi></span> }
            @if (item.note) { <span>ملاحظة: {{ item.note }}</span> }
            <span class="dc-hint">عدد المرات: {{ item.occurrences }}</span>
            <button type="button" class="dc-btn dc-btn--secondary" (click)="start(item)">إغلاق الحالة</button>
          </li>
        } @empty {
          <li class="dc-hint">لا توجد حالات مفتوحة.</li>
        }
      </ul>
      @if (cases.value().nextCursor) {
        <button type="button" class="dc-btn dc-btn--ghost" (click)="cursor.set(cases.value().nextCursor)">التالي</button>
      }
    }
    @if (selected(); as s) {
      <form class="reviews__resolve" novalidate (submit)="resolve($event)">
        <h2>إغلاق حالة <bdi class="dc-ltr" dir="ltr">{{ s.patient.recordNumber }}</bdi></h2>
        <label class="dc-label" for="resolution">النتيجة</label>
        <select id="resolution" class="dc-select" (change)="resolution.set($any($event.target).value)">
          @for (r of resolutions; track r.value) {
            <option [value]="r.value" [selected]="r.value === resolution()">{{ r.label }}</option>
          }
        </select>
        <label class="dc-label" for="resolution-reason">السبب (بدون تفاصيل طبية)</label>
        <textarea id="resolution-reason" class="dc-input" rows="2" maxlength="500" [value]="reason()" (input)="reason.set($any($event.target).value)"></textarea>
        <button type="submit" class="dc-btn dc-btn--primary" [disabled]="busy() || !reason().trim()">حفظ</button>
        <button type="button" class="dc-btn dc-btn--ghost" [disabled]="busy()" (click)="selected.set(null)">تراجع</button>
      </form>
    }
    @if (error(); as e) {
      <p class="reviews__error" role="alert">{{ e }}</p>
    }
  `,
  styles: `
    :host { display: grid; gap: 0.75rem; justify-items: start; }
    .reviews { display: grid; gap: 0.75rem; padding: 0; list-style: none; }
    .reviews li, .reviews__resolve { display: grid; gap: 0.25rem; justify-items: start; }
    .reviews__error { color: var(--dc-color-danger, #b3261e); }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminPatientReviewsPage {
  private readonly http = inject(HttpClient);
  protected readonly cursor = signal<string | null>(null);
  protected readonly cases = httpResource<ReviewCasePage>(() => {
    const cursor = this.cursor();
    return cursor ? `${REVIEW_CASES_URL}?cursor=${encodeURIComponent(cursor)}` : REVIEW_CASES_URL;
  });
  protected readonly selected = signal<ReviewCase | null>(null);
  protected readonly resolution = signal<string>('reviewed');
  protected readonly reason = signal('');
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly resolutions = RESOLUTIONS;
  protected readonly kindLabel = REVIEW_KIND_LABEL;
  protected readonly statusLabel = IDENTITY_STATUS_LABEL;
  protected readonly age = ageText;

  protected start(item: ReviewCase): void {
    this.selected.set(item);
    this.resolution.set('reviewed');
    this.reason.set('');
    this.error.set(null);
  }

  protected async resolve(event: Event): Promise<void> {
    event.preventDefault();
    const item = this.selected();
    if (!item || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    try {
      await firstValueFrom(
        this.http.post(`${REVIEW_CASES_URL}/${item.id}/resolution`, {
          resolution: this.resolution(),
          reason: this.reason().trim(),
          expectedVersion: item.version,
        }),
      );
      this.selected.set(null);
      this.cursor.set(null);
      this.cases.reload();
    } catch (failure) {
      // The case changed or was closed meanwhile: drop it and read the queue again.
      if (isVersionConflict(failure)) {
        this.selected.set(null);
        this.cases.reload();
      }

      this.error.set(patientProblemText(failure));
    } finally {
      this.busy.set(false);
    }
  }
}
