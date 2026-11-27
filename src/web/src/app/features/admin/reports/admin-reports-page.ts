import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { Icon } from '../../../shared/ui/icon/icon';
import { SectionHeading } from '../../../shared/ui/section-heading/section-heading';
import { formatLongDate } from '../../public/booking/booking-api';
import { APPOINTMENT_REPORT_URL, AppointmentReport, REPORT_ERROR_TEXT, ReportError, rangeProblem, reportError } from './admin-reports-api';

interface Range {
  readonly from: string;
  readonly to: string;
}

/**
 * /admin/reports (MVP-015, DEC-027): exact appointment counts for an inclusive clinic-local date range.
 *
 * - The first request sends no dates: the SERVER answers for the clinic's today, and the date inputs are filled from
 *   its answer (never from the browser's time zone).
 * - Only the latest request may change the page: an older answer that arrives late is ignored.
 * - The range is checked here for a quick message, and again by the server.
 * - Nothing is stored in the browser.
 */
@Component({
  selector: 'dc-admin-reports-page',
  imports: [Icon, SectionHeading],
  templateUrl: './admin-reports-page.html',
  styleUrl: './admin-reports-page.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminReportsPage {
  private readonly http = inject(HttpClient);
  private requestId = 0;
  private lastRange: Range | null = null;
  private active = true;

  protected readonly from = signal('');
  protected readonly to = signal('');
  protected readonly report = signal<AppointmentReport | null>(null);
  protected readonly loading = signal(true);
  protected readonly error = signal<ReportError | null>(null);
  protected readonly problem = signal<string | null>(null);
  protected readonly status = signal('');

  protected readonly errorText = computed(() => (this.error() ? REPORT_ERROR_TEXT[this.error()!] : ''));
  protected readonly canRetry = computed(() => this.error() !== 'forbidden' && this.error() !== 'timezone');
  protected readonly period = computed(() => {
    const r = this.report();
    if (!r) return '';
    return r.from === r.to ? formatLongDate(r.from) : `من ${formatLongDate(r.from)} إلى ${formatLongDate(r.to)}`;
  });

  constructor() {
    void this.load(null);
    inject(DestroyRef).onDestroy(() => {
      this.active = false;
      this.requestId++;
      this.report.set(null);
    });
  }

  protected setFrom(value: string): void {
    this.from.set(value);
    this.problem.set(null);
  }

  protected setTo(value: string): void {
    this.to.set(value);
    this.problem.set(null);
  }

  protected apply(event: Event): void {
    event.preventDefault();
    const problem = rangeProblem(this.from(), this.to());
    this.problem.set(problem);
    if (problem) return;
    void this.load({ from: this.from(), to: this.to() });
  }

  protected retry(): void {
    void this.load(this.lastRange);
  }

  private async load(range: Range | null): Promise<void> {
    const id = ++this.requestId;
    this.lastRange = range;
    this.loading.set(true);
    this.error.set(null);
    this.status.set('جارٍ إعداد التقرير…');
    try {
      const report = await firstValueFrom(
        this.http.get<AppointmentReport>(APPOINTMENT_REPORT_URL, range ? { params: { from: range.from, to: range.to } } : {}),
      );
      if (!this.active || id !== this.requestId) return; // superseded by a newer selection
      this.report.set(report);
      this.from.set(report.from);
      this.to.set(report.to);
      this.status.set(`تم تحديث التقرير: ${report.total} موعدًا.`);
    } catch (error) {
      if (!this.active || id !== this.requestId) return;
      this.report.set(null); // never show counts of another period next to an error
      this.error.set(reportError(error));
      this.status.set('تعذّر إعداد التقرير.');
    } finally {
      if (this.active && id === this.requestId) this.loading.set(false);
    }
  }
}
