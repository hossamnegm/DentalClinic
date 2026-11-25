import { HttpClient, HttpErrorResponse, HttpHeaders } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, OnInit, WritableSignal, computed, inject, input, output, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { Icon } from '../../../shared/ui/icon/icon';
import { formatDayMonth } from '../../public/booking/booking-api';
import { AttemptKey } from '../clinic/clinic-admin-api';
import { BLOCK_REASON_MAX, CALENDAR_BLOCKS_URL, CalendarBlock, blockError, blockTimeLabel } from './calendar-blocks-api';

/**
 * One persisted manual block in the calendar: the interval exactly as the server stored it (clinic zone), the doctor
 * and the internal reason. Release needs an explicit confirmation and sends the loaded version; the parent reloads.
 */
@Component({
  selector: 'dc-calendar-block-item',
  imports: [Icon],
  template: `
    <article class="block" [attr.aria-label]="'وقت محجوب: ' + time()">
      <p class="block__head">
        <span class="dc-badge dc-badge--neutral"><dc-icon name="clock" [size]="14" /> وقت محجوب</span>
        <bdi class="block__time dc-ltr" dir="ltr">{{ time() }}</bdi>
      </p>
      @if (!compact()) {
        <p class="block__doctor">{{ block().doctor.name ?? 'طبيب غير معروف' }}</p>
      }
      <p class="block__reason">{{ block().reason }}</p>
      @if (error(); as e) {
        <p class="block__error" role="alert">{{ e }}</p>
      }
      @if (block().canRelease) {
        @if (confirming()) {
          <span class="block__confirm" role="group" aria-label="تأكيد تحرير الوقت">
            <button type="button" class="dc-btn dc-btn--secondary" [disabled]="busy()" (click)="release()">
              {{ busy() ? 'جارٍ التحرير…' : 'تأكيد التحرير' }}
            </button>
            <button type="button" class="dc-btn dc-btn--ghost" [disabled]="busy()" (click)="confirming.set(false)">تراجع</button>
          </span>
        } @else {
          <button type="button" class="dc-btn dc-btn--ghost" (click)="confirming.set(true); error.set(null)">تحرير الوقت</button>
        }
      }
    </article>
  `,
  styleUrl: './calendar-blocks.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class CalendarBlockItem {
  private readonly http = inject(HttpClient);

  readonly block = input.required<CalendarBlock>();
  readonly compact = input(false);
  /** Emitted after a committed release (or when the server says the view is stale): the page reloads. */
  readonly changed = output<string>();

  protected readonly confirming = signal(false);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly time = computed(() => blockTimeLabel(this.block(), formatDayMonth));

  protected async release(): Promise<void> {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    try {
      await firstValueFrom(this.http.post(`${CALENDAR_BLOCKS_URL}/${this.block().id}/release`, { expectedVersion: this.block().version }));
      this.confirming.set(false);
      this.changed.emit('تم تحرير الوقت وأصبح متاحًا للحجز إن كان ضمن ساعات العمل.');
    } catch (failure) {
      const { message, stale } = blockError(failure);
      this.error.set(message);
      if (stale) this.changed.emit(message);
    } finally {
      this.busy.set(false);
    }
  }
}

/**
 * Create a manual block: doctor, clinic-local start/end (the end may be on a later date) and an internal reason. One
 * Idempotency-Key per attempt (reused on retry, replaced when the form changes). The server converts the local times
 * in the configured clinic zone and refuses DST gaps/repeats; the persisted interval is shown back from the response.
 */
@Component({
  selector: 'dc-calendar-block-form',
  template: `
    <form class="block-form" novalidate (submit)="submit($event)" aria-labelledby="block-form-title">
      <h3 id="block-form-title" class="block-form__title">حجب وقت لطبيب</h3>
      <p class="dc-hint">يمنع الحجز الإلكتروني في هذه الفترة فقط. لا يغيّر ساعات العمل أو أيام الإغلاق، ولا يتداخل مع موعد محجوز.</p>
      <div class="block-form__grid">
        <div class="dc-field">
          <label class="dc-label" for="block-doctor">الطبيب</label>
          <select id="block-doctor" class="dc-select" aria-required="true" [value]="doctorId()" (change)="set(doctorId, $any($event.target).value)">
            <option value="">اختر الطبيب</option>
            @for (doctor of doctors(); track doctor.id) {
              <option [value]="doctor.id">{{ doctor.name }}</option>
            }
          </select>
        </div>
        <div class="dc-field">
          <label class="dc-label" for="block-start-date">تاريخ البداية</label>
          <input id="block-start-date" class="dc-input" type="date" aria-required="true" [value]="startDate()" (change)="setStartDate($any($event.target).value)" />
        </div>
        <div class="dc-field">
          <label class="dc-label" for="block-start-time">من</label>
          <input id="block-start-time" class="dc-input" type="time" step="300" aria-required="true" [value]="startTime()" (input)="set(startTime, $any($event.target).value)" />
        </div>
        <div class="dc-field">
          <label class="dc-label" for="block-end-date">تاريخ النهاية</label>
          <input id="block-end-date" class="dc-input" type="date" aria-required="true" [value]="endDate()" (change)="set(endDate, $any($event.target).value)" />
        </div>
        <div class="dc-field">
          <label class="dc-label" for="block-end-time">إلى</label>
          <input id="block-end-time" class="dc-input" type="time" step="300" aria-required="true" [value]="endTime()" (input)="set(endTime, $any($event.target).value)" />
        </div>
        <div class="dc-field block-form__reason">
          <label class="dc-label" for="block-reason">السبب (داخلي)</label>
          <input id="block-reason" class="dc-input" type="text" autocomplete="off" aria-required="true" [attr.maxlength]="reasonMax"
            aria-describedby="block-reason-hint" [value]="reason()" (input)="set(reason, $any($event.target).value)" />
          <span class="dc-hint" id="block-reason-hint">يظهر للموظفين فقط، ولا يظهر للمرضى.</span>
        </div>
      </div>
      <p class="dc-hint">الأوقات بتوقيت العيادة<bdi class="dc-ltr" dir="ltr">{{ timeZone() ? ' (' + timeZone() + ')' : '' }}</bdi>.</p>
      @if (error(); as e) {
        <p class="block__error" role="alert">{{ e }}</p>
      }
      <div class="block-form__actions">
        <button type="submit" class="dc-btn dc-btn--primary" [disabled]="busy()">{{ busy() ? 'جارٍ الحفظ…' : 'حجب الوقت' }}</button>
        <button type="button" class="dc-btn dc-btn--ghost" [disabled]="busy()" (click)="closed.emit()">إغلاق</button>
      </div>
    </form>
  `,
  styleUrl: './calendar-blocks.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class CalendarBlockForm implements OnInit {
  private readonly http = inject(HttpClient);
  private readonly key = new AttemptKey();

  readonly doctors = input<readonly { id: string; name: string }[]>([]);
  readonly timeZone = input<string | null>(null);
  readonly initialDate = input<string | null>(null);
  readonly initialDoctorId = input('');
  readonly created = output<CalendarBlock>();
  readonly closed = output<void>();

  protected readonly reasonMax = BLOCK_REASON_MAX;
  protected readonly doctorId = signal('');
  protected readonly startDate = signal('');
  protected readonly startTime = signal('');
  protected readonly endDate = signal('');
  protected readonly endTime = signal('');
  protected readonly reason = signal('');
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);

  ngOnInit(): void {
    this.doctorId.set(this.initialDoctorId());
    this.startDate.set(this.initialDate() ?? '');
    this.endDate.set(this.initialDate() ?? '');
  }

  protected set(field: WritableSignal<string>, value: string): void {
    field.set(value);
    this.key.reset(); // a changed form is a new attempt
    this.error.set(null);
  }

  protected setStartDate(value: string): void {
    if (!this.endDate() || this.endDate() === this.startDate()) this.endDate.set(value);
    this.set(this.startDate, value);
  }

  protected async submit(event: Event): Promise<void> {
    event.preventDefault();
    if (this.busy()) return;
    const reason = this.reason().trim();
    const valid = /^\d{4}-\d{2}-\d{2}$/;
    const time = /^\d{2}:\d{2}$/;
    if (!this.doctorId() || !valid.test(this.startDate()) || !valid.test(this.endDate()) || !time.test(this.startTime()) || !time.test(this.endTime()) || !reason) {
      this.error.set('أكمل الطبيب وتاريخ ووقت البداية والنهاية والسبب.');
      return;
    }
    this.busy.set(true);
    this.error.set(null);
    try {
      const block = await firstValueFrom(
        this.http.post<CalendarBlock>(
          CALENDAR_BLOCKS_URL,
          { doctorId: this.doctorId(), start: `${this.startDate()}T${this.startTime()}`, end: `${this.endDate()}T${this.endTime()}`, reason },
          { headers: new HttpHeaders({ 'Idempotency-Key': this.key.get() }) },
        ),
      );
      this.key.reset();
      this.reason.set('');
      this.startTime.set('');
      this.endTime.set('');
      this.created.emit(block);
    } catch (failure) {
      const { message } = blockError(failure);
      this.error.set(message);
      // An HTTP answer means the attempt is settled; only a network failure keeps the key for a safe retry.
      if (failure instanceof HttpErrorResponse && failure.status !== 0) this.key.reset();
    } finally {
      this.busy.set(false);
    }
  }
}
