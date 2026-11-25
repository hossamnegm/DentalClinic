import { HttpClient, HttpHeaders } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Observable, firstValueFrom } from 'rxjs';
import { Icon } from '../../../shared/ui/icon/icon';
import { SectionHeading } from '../../../shared/ui/section-heading/section-heading';
import { formatLongDate } from '../../public/booking/booking-api';
import { AttemptKey, CLINIC_ADMIN, Closure, DoctorSchedule, WEEKDAYS, WorkingHours, clinicError } from './clinic-admin-api';

interface HoursForm {
  readonly weekday: string;
  readonly start: string;
  readonly end: string;
}

interface ClosureForm {
  readonly date: string;
  readonly fullDay: boolean;
  readonly start: string;
  readonly end: string;
  readonly note: string;
}

const NEW_HOURS: HoursForm = { weekday: '0', start: '', end: '' };
const NEW_CLOSURE: ClosureForm = { date: '', fullDay: true, start: '', end: '', note: '' };
const TIME = /^([01]\d|2[0-3]):[0-5]\d$/;

/**
 * /admin/doctors/:id/schedule: weekly working hours (clinic-local HH:mm, split shifts allowed, no overnight periods)
 * and dated closures (full or partial day; there are no "extra opening" exceptions). The server refuses overlaps and
 * any change that would invalidate an upcoming booking, and lists the affected references.
 */
@Component({
  selector: 'dc-admin-doctor-schedule-page',
  imports: [Icon, RouterLink, SectionHeading],
  templateUrl: './admin-doctor-schedule-page.html',
  styleUrl: './clinic-admin.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminDoctorSchedulePage {
  private readonly http = inject(HttpClient);
  private request = 0;
  private readonly hoursKey = new AttemptKey();
  private readonly closureKey = new AttemptKey();

  /** Route parameter (component input binding). */
  readonly id = input.required<string>();

  protected readonly weekdays = WEEKDAYS;
  protected readonly longDate = formatLongDate;
  protected readonly loading = signal(true);
  protected readonly loadFailed = signal(false);
  protected readonly schedule = signal<DoctorSchedule | null>(null);
  protected readonly busy = signal<string | null>(null);
  protected readonly error = signal<{ message: string; stale: boolean; references: string[] } | null>(null);
  protected readonly notice = signal('');
  protected readonly hoursForm = signal<HoursForm>(NEW_HOURS);
  protected readonly editingHours = signal<WorkingHours | null>(null);
  protected readonly closureForm = signal<ClosureForm>(NEW_CLOSURE);
  protected readonly editingClosure = signal<Closure | null>(null);
  protected readonly confirming = signal<string | null>(null);

  protected readonly byDay = computed(() =>
    this.weekdays.map((name, day) => ({ day, name, periods: (this.schedule()?.workingHours ?? []).filter((h) => h.weekday === day) })),
  );
  protected readonly hoursDirty = computed(() => {
    const f = this.hoursForm();
    const e = this.editingHours();
    return e ? f.weekday !== String(e.weekday) || f.start !== e.start || f.end !== e.end : f.start !== '' || f.end !== '';
  });
  protected readonly closureDirty = computed(() => {
    const f = this.closureForm();
    return this.editingClosure() !== null || f.date !== '' || f.note !== '';
  });

  constructor() {
    // Reload whenever the route's doctor changes; an older response for another doctor is discarded.
    effect(() => {
      this.id();
      untracked(() => void this.load());
    });
  }

  protected async load(): Promise<void> {
    const id = ++this.request;
    this.loading.set(true);
    this.loadFailed.set(false);
    try {
      const schedule = await firstValueFrom(this.http.get<DoctorSchedule>(`${CLINIC_ADMIN}/doctors/${this.id()}/schedule`));
      if (id !== this.request) return;
      this.schedule.set(schedule);
    } catch {
      if (id === this.request) {
        this.schedule.set(null);
        this.loadFailed.set(true);
      }
    } finally {
      if (id === this.request) this.loading.set(false);
    }
  }

  // ---- working hours ----

  protected setHours(field: keyof HoursForm, value: string): void {
    this.hoursForm.update((f) => ({ ...f, [field]: value }));
    this.hoursKey.reset();
  }

  protected editHours(hours: WorkingHours): void {
    this.editingHours.set(hours);
    this.hoursForm.set({ weekday: String(hours.weekday), start: hours.start, end: hours.end });
  }

  protected cancelHours(): void {
    this.editingHours.set(null);
    this.hoursForm.set(NEW_HOURS);
    this.hoursKey.reset();
  }

  protected async saveHours(event: Event): Promise<void> {
    event.preventDefault();
    const f = this.hoursForm();
    if (!TIME.test(f.start) || !TIME.test(f.end) || f.start >= f.end) {
      this.error.set({ message: 'أدخل بداية ونهاية بصيغة HH:mm، والنهاية بعد البداية في نفس اليوم.', stale: false, references: [] });
      return;
    }
    const body = { weekday: Number(f.weekday), start: f.start, end: f.end };
    const editing = this.editingHours();
    const base = `${CLINIC_ADMIN}/doctors/${this.id()}/working-hours`;
    await this.run('hours', editing ? 'تم تعديل الفترة.' : 'تمت إضافة الفترة.', () =>
      editing
        ? this.http.put(`${base}/${editing.id}`, { ...body, expectedVersion: editing.version })
        : this.http.post(base, body, { headers: new HttpHeaders({ 'Idempotency-Key': this.hoursKey.get() }) }),
    );
    if (!this.error()) this.cancelHours();
  }

  protected async deleteHours(hours: WorkingHours): Promise<void> {
    this.confirming.set(null);
    await this.run(hours.id, 'تم حذف الفترة.', () =>
      this.http.delete(`${CLINIC_ADMIN}/doctors/${this.id()}/working-hours/${hours.id}`, { params: { expectedVersion: hours.version } }),
    );
  }

  // ---- closures ----

  protected setClosure<K extends keyof ClosureForm>(field: K, value: ClosureForm[K]): void {
    this.closureForm.update((f) => ({ ...f, [field]: value }));
    this.closureKey.reset();
  }

  protected editClosure(closure: Closure): void {
    this.editingClosure.set(closure);
    this.closureForm.set({ date: closure.date, fullDay: closure.start === null, start: closure.start ?? '', end: closure.end ?? '', note: closure.note ?? '' });
  }

  protected cancelClosure(): void {
    this.editingClosure.set(null);
    this.closureForm.set(NEW_CLOSURE);
    this.closureKey.reset();
  }

  protected async saveClosure(event: Event): Promise<void> {
    event.preventDefault();
    const f = this.closureForm();
    if (!/^\d{4}-\d{2}-\d{2}$/.test(f.date) || (!f.fullDay && (!TIME.test(f.start) || !TIME.test(f.end) || f.start >= f.end))) {
      this.error.set({ message: 'اختر التاريخ، وللإغلاق الجزئي أدخل بداية ونهاية صحيحتين.', stale: false, references: [] });
      return;
    }
    const body = { date: f.date, start: f.fullDay ? null : f.start, end: f.fullDay ? null : f.end, note: f.note.trim() || null };
    const editing = this.editingClosure();
    const base = `${CLINIC_ADMIN}/doctors/${this.id()}/closures`;
    await this.run('closure', editing ? 'تم تعديل الإغلاق.' : 'تمت إضافة الإغلاق.', () =>
      editing
        ? this.http.put(`${base}/${editing.id}`, { ...body, expectedVersion: editing.version })
        : this.http.post(base, body, { headers: new HttpHeaders({ 'Idempotency-Key': this.closureKey.get() }) }),
    );
    if (!this.error()) this.cancelClosure();
  }

  protected async deleteClosure(closure: Closure): Promise<void> {
    this.confirming.set(null);
    await this.run(closure.id, 'تم حذف الإغلاق.', () =>
      this.http.delete(`${CLINIC_ADMIN}/doctors/${this.id()}/closures/${closure.id}`, { params: { expectedVersion: closure.version } }),
    );
  }

  private async run(target: string, success: string, call: () => Observable<unknown>): Promise<void> {
    if (this.busy()) return;
    this.busy.set(target);
    this.error.set(null);
    this.notice.set('');
    try {
      await firstValueFrom(call());
      this.notice.set(success);
      await this.load();
    } catch (error) {
      this.error.set(clinicError(error));
    } finally {
      this.busy.set(null);
    }
  }
}
