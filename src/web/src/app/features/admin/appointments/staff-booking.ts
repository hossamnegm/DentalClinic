import { HttpClient, HttpHeaders, HttpResourceRequest, httpResource } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, OnInit, WritableSignal, computed, inject, input, output, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { Icon } from '../../../shared/ui/icon/icon';
import {
  AvailabilityResponse,
  E164_PATTERN,
  ItemsResponse,
  PublicService,
  formatLongDate,
  formatMinutes,
  localTime,
  normalizePhone,
  problemOf,
} from '../../public/booking/booking-api';
import { AttemptKey } from '../clinic/clinic-admin-api';
import { STATUS_LABEL } from './admin-appointments-api';
import {
  IMMEDIATE_REASON_MAX,
  IMMEDIATE_SLOTS_URL,
  ImmediateSlotsResponse,
  PatientChoice,
  PATIENT_NAME_MAX,
  PATIENT_NAME_MIN,
  STAFF_BOOKING_URL,
  StaffBookingMode,
  StaffBookingReceipt,
  staffBookingError,
} from './staff-booking-api';
import { AdminAuth } from '../auth/admin-auth';
import { PatientPicker } from '../patients/patient-picker';
import { PatientRecord } from '../patients/patients-api';

/**
 * Staff booking (MVP-010, DEC-023): doctor → eligible service → clinic-local date → a time from the server's real
 * availability → mandatory patient name and E.164 mobile → confirm. No patient OTP: the staff session authorizes it.
 *
 * - The catalog and availability come from the same public endpoints patients use, so the same schedule rules apply;
 *   the server revalidates everything again when the booking commits.
 * - One Idempotency-Key per attempt: a lost response or a 5xx is retried with the SAME key (the server replays the
 *   committed booking instead of booking twice); any change to patient, doctor, service, date or time is a new attempt.
 * - Success is shown only from the server's receipt, by its CURRENT status: a replay of a booking that was cancelled
 *   meanwhile is reported as such, never as a new booking. The stored (not the typed) patient name is shown.
 * - Availability requests are cancelled when the selection changes, so a late answer cannot overwrite a newer one.
 * - Nothing is stored in the browser; patient data lives in this component only.
 * - MVP-014 «حجز فوري من الإدارة»: an explicit mode for TODAY inside the minimum lead time, with a mandatory
 *   administrative reason. Its times come from the staff-only preview (never the public endpoint); it bypasses only
 *   the lead time, never hours, grid, closures, blocks or occupancy. Changing mode or reason is a new attempt.
 */
@Component({
  selector: 'dc-staff-booking-form',
  imports: [Icon, PatientPicker],
  templateUrl: './staff-booking.html',
  styleUrl: './staff-booking.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class StaffBookingForm implements OnInit {
  private readonly http = inject(HttpClient);
  private readonly key = new AttemptKey();

  readonly doctors = input<readonly { id: string; name: string }[]>([]);
  readonly initialDoctorId = input('');
  readonly initialDate = input<string | null>(null);
  /** A committed booking (by its receipt); the page reloads its calendar. */
  readonly booked = output<StaffBookingReceipt>();
  readonly closed = output<void>();

  protected readonly nameMin = PATIENT_NAME_MIN;
  protected readonly nameMax = PATIENT_NAME_MAX;
  protected readonly reasonMax = IMMEDIATE_REASON_MAX;
  protected readonly mode = signal<StaffBookingMode>('regular');
  protected readonly reason = signal('');
  protected readonly doctorId = signal('');
  protected readonly serviceId = signal('');
  protected readonly date = signal('');
  protected readonly slotStart = signal('');
  protected readonly patientName = signal('');
  protected readonly phone = signal('');

  protected readonly auth = inject(AdminAuth);
  /** EDHR-002B record choice. A grant is only ever added by the explicit option with a reason. */
  protected readonly patientChoice = signal<PatientChoice>('auto');
  protected readonly selectedPatient = signal<PatientRecord | null>(null);
  protected readonly acknowledgeDuplicate = signal(false);
  protected readonly allowSelfService = signal(false);
  protected readonly grantReason = signal('');

  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly fieldErrors = signal<Readonly<Record<string, string>>>({});
  protected readonly canRetry = signal(false);
  protected readonly receipt = signal<StaffBookingReceipt | null>(null);

  protected readonly servicesResource = httpResource<ItemsResponse<PublicService>>(() => '/api/services');
  protected readonly services = computed(() => {
    const doctor = this.doctorId();
    const all = this.servicesResource.hasValue() ? this.servicesResource.value().items : [];
    return doctor ? all.filter((s) => s.doctorIds.includes(doctor)) : [];
  });
  protected readonly service = computed(() => this.services().find((s) => s.id === this.serviceId()) ?? null);

  /**
   * Re-requested (the previous request cancelled) whenever mode, doctor, service or date changes. Normal mode uses the
   * public availability (lead time applies); immediate mode uses the staff-only preview for today.
   */
  protected readonly availability = httpResource<AvailabilityResponse | ImmediateSlotsResponse>((): HttpResourceRequest | undefined => {
    const doctorId = this.doctorId();
    const serviceId = this.service()?.id;
    if (!doctorId || !serviceId) return undefined;
    if (this.mode() === 'immediate') return { url: IMMEDIATE_SLOTS_URL, params: { doctorId, serviceId } };
    const date = this.date();
    return /^\d{4}-\d{2}-\d{2}$/.test(date) ? { url: '/api/availability', params: { doctorId, serviceId, date } } : undefined;
  });
  /** Immediate mode: the server's clinic-local today (the only bookable day in that mode). */
  protected readonly immediateDate = computed(() => (this.mode() === 'immediate' && this.availability.hasValue() ? this.availability.value().date : null));
  protected readonly availabilityProblem = computed(() => problemOf(this.availability.error()));
  protected readonly slots = computed(() => (this.availability.hasValue() ? this.availability.value().slots : []));
  protected readonly slot = computed(() => this.slots().find((s) => s.startAtUtc === this.slotStart()) ?? null);
  protected readonly window = computed(() => {
    const value = this.availability.hasValue() ? this.availability.value() : null;
    return value && 'bookingWindow' in value ? value.bookingWindow : (this.availabilityProblem()?.bookingWindow ?? null);
  });
  protected readonly timeZone = computed(() => (this.availability.hasValue() ? this.availability.value().timeZone : null));

  protected readonly format = { formatLongDate, formatMinutes, localTime };
  protected readonly statusLabel = STATUS_LABEL;

  constructor() {
    inject(DestroyRef).onDestroy(() => {
      // Patient data is dropped with the form.
      this.patientName.set('');
      this.phone.set('');
      this.receipt.set(null);
    });
  }

  ngOnInit(): void {
    const doctors = this.doctors();
    const initial = this.initialDoctorId();
    this.doctorId.set(initial || (doctors.length === 1 ? doctors[0].id : ''));
    this.date.set(this.initialDate() ?? '');
  }

  protected setDoctor(value: string): void {
    if (value === this.doctorId()) return;
    this.doctorId.set(value);
    if (!this.services().some((s) => s.id === this.serviceId())) this.serviceId.set('');
    if (!this.serviceId() && this.services().length === 1) this.serviceId.set(this.services()[0].id);
    this.selectionChanged();
  }

  protected setService(value: string): void {
    this.serviceId.set(value);
    this.selectionChanged();
  }

  protected setDate(value: string): void {
    this.date.set(value);
    this.selectionChanged();
  }

  protected setMode(value: StaffBookingMode): void {
    if (value === this.mode()) return;
    this.mode.set(value);
    this.reason.set('');
    this.fieldErrors.set({});
    this.selectionChanged();
  }

  protected setReason(value: string): void {
    this.reason.set(value);
    this.newAttempt();
  }

  protected setSlot(value: string): void {
    this.slotStart.set(value);
    this.newAttempt();
  }

  protected setPatient(field: WritableSignal<string>, value: string): void {
    field.set(value);
    if (field === this.phone) this.selectedPatient.set(null); // a selection belongs to the phone it was found by
    this.newAttempt();
  }

  protected setChoice(choice: PatientChoice): void {
    this.patientChoice.set(choice);
    this.selectedPatient.set(null);
    this.acknowledgeDuplicate.set(false);
    this.allowSelfService.set(false);
    this.grantReason.set('');
    this.newAttempt();
  }

  protected pickPatient(record: PatientRecord): void {
    this.selectedPatient.set(record);
    if (this.patientName().trim().length < PATIENT_NAME_MIN) this.patientName.set(record.fullName);
    this.newAttempt();
  }

  protected setOption<T>(field: WritableSignal<T>, value: T): void {
    field.set(value);
    this.newAttempt();
  }

  protected retryAvailability(): void {
    this.availability.reload();
  }

  protected async submit(event: Event): Promise<void> {
    event.preventDefault();
    if (this.busy()) return;
    const name = this.patientName().trim();
    const phone = normalizePhone(this.phone().trim());
    const slot = this.slot();
    const errors: Record<string, string> = {};
    if (name.length < PATIENT_NAME_MIN || name.length > PATIENT_NAME_MAX || /\p{Cc}/u.test(name)) {
      errors['patientName'] = `اكتب اسم المريض (${PATIENT_NAME_MIN} إلى ${PATIENT_NAME_MAX} حرفًا).`;
    }
    if (!E164_PATTERN.test(phone)) {
      errors['phone'] = 'اكتب رقم الجوال بالصيغة الدولية: + ثم رمز الدولة ثم الرقم، بأرقام لاتينية.';
    }
    if (!this.doctorId() || !this.service() || !slot) {
      errors['slot'] = 'اختر الطبيب والخدمة واليوم ثم وقتًا متاحًا.';
    }
    const immediate = this.mode() === 'immediate';
    const reason = this.reason().trim();
    if (immediate && (reason.length < 1 || reason.length > IMMEDIATE_REASON_MAX)) {
      errors['reason'] = `اكتب سبب الحجز الفوري (حتى ${IMMEDIATE_REASON_MAX} حرف، بدون تفاصيل طبية).`;
    }
    const choice = this.patientChoice();
    const selected = this.selectedPatient();
    const allow = choice !== 'auto' && this.allowSelfService();
    const grantReason = this.grantReason().trim();
    if (choice === 'selected' && !selected) {
      errors['patientId'] = 'ابحث عن سجلات الرقم واختر السجل المقصود.';
    }
    if (allow && !grantReason) {
      errors['grantReason'] = 'اكتب سبب السماح لهذا الرقم بإدارة الحجز.';
    }
    this.fieldErrors.set(errors);
    if (Object.keys(errors).length > 0) return;

    this.phone.set(phone);
    this.busy.set(true);
    this.error.set(null);
    this.canRetry.set(false);
    try {
      const receipt = await firstValueFrom(
        this.http.post<StaffBookingReceipt>(
          STAFF_BOOKING_URL,
          {
            patientName: name,
            phone,
            doctorId: this.doctorId(),
            serviceId: this.service()!.id,
            startAtUtc: slot!.startAtUtc,
            ...(immediate ? { immediateBooking: true, reason } : {}),
            ...(choice === 'selected' ? { patientId: selected!.id } : {}),
            ...(choice === 'new' ? { createNewPatient: true, acknowledgeDuplicate: this.acknowledgeDuplicate() } : {}),
            ...(allow ? { allowPhoneSelfService: true, grantReason } : {}),
          },
          { headers: new HttpHeaders({ 'Idempotency-Key': this.key.get() }) },
        ),
      );
      this.key.reset();
      this.receipt.set(receipt);
      this.booked.emit(receipt);
    } catch (failure) {
      const { message, kind, fields } = staffBookingError(failure);
      this.error.set(message);
      if (kind === 'retry') {
        this.canRetry.set(true); // same key: the server replays or completes exactly once
        return;
      }

      this.key.reset();
      if (kind === 'slot') {
        this.slotStart.set('');
        this.availability.reload();
      } else if (kind === 'catalog') {
        this.serviceId.set('');
        this.slotStart.set('');
        this.servicesResource.reload();
      } else if (kind === 'invalid') {
        this.fieldErrors.set(
          Object.fromEntries(
            fields.map((f) => [f === 'doctorId' || f === 'serviceId' || f === 'startAtUtc' ? 'slot' : f === 'immediateBooking' ? 'reason' : f, 'راجع هذا الحقل.']),
          ),
        );
      }
    } finally {
      this.busy.set(false);
    }
  }

  /** After a receipt: a fresh form for the next patient (same doctor and date). */
  protected bookAnother(): void {
    this.receipt.set(null);
    this.patientName.set('');
    this.phone.set('');
    this.slotStart.set('');
    this.reason.set('');
    this.setChoice('auto');
    this.error.set(null);
    this.fieldErrors.set({});
    this.key.reset();
    this.availability.reload();
  }

  private selectionChanged(): void {
    this.slotStart.set('');
    this.newAttempt();
  }

  private newAttempt(): void {
    this.key.reset();
    this.canRetry.set(false);
    this.error.set(null);
  }
}
