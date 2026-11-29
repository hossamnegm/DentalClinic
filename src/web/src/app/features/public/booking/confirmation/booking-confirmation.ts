import { HttpClient, HttpHeaders, httpResource } from '@angular/common/http';
import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  untracked,
} from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { CallLink } from '../../../../shared/ui/call-link/call-link';
import { Icon } from '../../../../shared/ui/icon/icon';
import {
  AppointmentReceipt,
  AvailabilitySlot,
  BookingCapabilities,
  E164_PATTERN,
  OtpSendResponse,
  OtpVerifyResponse,
  PublicDoctor,
  PublicService,
  formatLongDate,
  localTime,
  newIdempotencyKey,
  normalizePhone,
  problemOf,
} from '../booking-api';

type Stage = 'details' | 'code' | 'ready' | 'submitting' | 'done';

const NAME_MIN = 2;
const NAME_MAX = 100;

/**
 * Patient details → OTP → confirmation → receipt, for the slot chosen on /book.
 *
 * Rules:
 * - Patient data is requested only when the server says online booking is enabled (GET /api/booking/capabilities).
 * - The verification token lives in memory only (never storage, never a URL).
 * - Each confirmation attempt has its own Idempotency-Key; a network or temporary failure retries with the SAME key,
 *   so a retry can never create a second appointment.
 * - "Booked" is shown only from the server's 201/200 receipt, never from availability or OTP success.
 */
@Component({
  selector: 'dc-booking-confirmation',
  imports: [CallLink, Icon],
  templateUrl: './booking-confirmation.html',
  styleUrl: './booking-confirmation.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BookingConfirmation {
  private readonly http = inject(HttpClient);

  readonly service = input<PublicService | null>(null);
  readonly doctor = input<PublicDoctor | null>(null);
  readonly slot = input<AvailabilitySlot | null>(null);
  readonly date = input<string>('');

  /** The chosen time was taken or is no longer bookable: the page must refresh availability. */
  readonly slotTaken = output<void>();
  /** A booking was committed by the server. */
  readonly booked = output<AppointmentReceipt>();

  protected readonly capabilities = httpResource<BookingCapabilities>(() => '/api/booking/capabilities');
  protected readonly onlineBooking = computed(() => this.capabilities.hasValue() && this.capabilities.value().onlineBooking);

  protected readonly stage = signal<Stage>('details');
  protected readonly busy = signal(false);
  protected readonly message = signal<{ kind: 'error' | 'info'; text: string } | null>(null);

  protected readonly name = signal('');
  protected readonly phone = signal('');
  protected readonly code = signal('');
  protected readonly nameError = signal<string | null>(null);
  protected readonly phoneError = signal<string | null>(null);
  protected readonly codeError = signal<string | null>(null);

  private challengeId: string | null = null;
  private token: string | null = null;
  private attempt: { slot: string; key: string } | null = null;
  protected readonly receipt = signal<AppointmentReceipt | null>(null);
  protected readonly canRetry = signal(false);

  private readonly resendAt = signal(0);
  private readonly tick = signal(Date.now());
  protected readonly resendIn = computed(() => Math.max(0, Math.ceil((this.resendAt() - this.tick()) / 1000)));

  protected readonly format = { formatLongDate, localTime };

  constructor() {
    const timer = setInterval(() => this.tick.set(Date.now()), 1000);
    inject(DestroyRef).onDestroy(() => {
      clearInterval(timer);
      this.token = null; // drop the bearer token with the page
    });

    // A different time invalidates any pending confirmation attempt (a new attempt gets a new key).
    effect(() => {
      const slot = this.slot();
      untracked(() => {
        if (this.stage() === 'done') return;
        this.canRetry.set(false);
        if (slot?.startAtUtc !== this.attempt?.slot) this.attempt = null;
        if (this.stage() === 'submitting') this.stage.set('ready');
      });
    });
  }

  protected async sendCode(): Promise<void> {
    if (this.busy()) return;
    const name = this.name().trim();
    const phone = normalizePhone(this.phone());
    this.nameError.set(name.length < NAME_MIN || name.length > NAME_MAX ? `اكتب الاسم (${NAME_MIN} إلى ${NAME_MAX} حرفًا).` : null);
    this.phoneError.set(E164_PATTERN.test(phone) ? null : 'اكتب الرقم بالصيغة الدولية: + ثم رمز الدولة ثم الرقم، بأرقام لاتينية.');
    if (this.nameError() || this.phoneError()) return;

    this.phone.set(phone);
    this.busy.set(true);
    this.message.set(null);
    try {
      const sent = await firstValueFrom(this.http.post<OtpSendResponse>('/api/otp/send', { phone }));
      this.challengeId = sent.challengeId;
      this.resendAt.set(Date.now() + sent.resendAfterSeconds * 1000);
      this.code.set('');
      this.codeError.set(null);
      this.stage.set('code');
      this.message.set({ kind: 'info', text: 'أرسلنا رمز التحقق إلى رقم هاتفك.' });
    } catch (error) {
      const problem = problemOf(error);
      if (problem?.retryAfterSeconds) this.resendAt.set(Date.now() + problem.retryAfterSeconds * 1000);
      this.message.set({ kind: 'error', text: this.otpSendError(problem?.code ?? null, problem?.status ?? 0) });
    } finally {
      this.busy.set(false);
    }
  }

  protected async verifyCode(): Promise<void> {
    if (this.busy() || !this.challengeId) return;
    const code = this.code().trim();
    if (!/^\d{6}$/.test(code)) {
      this.codeError.set('اكتب الرمز المكوّن من 6 أرقام.');
      return;
    }

    this.busy.set(true);
    this.codeError.set(null);
    this.message.set(null);
    try {
      const verified = await firstValueFrom(
        this.http.post<OtpVerifyResponse>('/api/otp/verify', {
          challengeId: this.challengeId,
          code,
          fullName: this.name().trim(),
        }),
      );
      this.token = verified.verificationToken;
      this.challengeId = null;
      this.stage.set('ready');
      this.message.set({ kind: 'info', text: 'تم التحقق من رقم هاتفك. راجع التفاصيل ثم أكّد الحجز.' });
    } catch (error) {
      const problem = problemOf(error);
      if (problem?.code === 'otp.code_incorrect') {
        const left = problem.attemptsRemaining ?? 0;
        this.codeError.set(`الرمز غير صحيح. المحاولات المتبقية: ${left}.`);
      } else if (problem?.code === 'otp.challenge_unavailable') {
        this.challengeId = null;
        this.codeError.set('انتهت صلاحية هذا الرمز أو استُخدم. اطلب رمزًا جديدًا.');
      } else {
        this.message.set({ kind: 'error', text: this.genericError(problem?.status ?? 0) });
      }
    } finally {
      this.busy.set(false);
    }
  }

  protected async confirm(): Promise<void> {
    const slot = this.slot();
    const service = this.service();
    const doctor = this.doctor();
    if (this.busy() || !slot || !service || !doctor || !this.token) return;

    if (this.attempt?.slot !== slot.startAtUtc) {
      this.attempt = { slot: slot.startAtUtc, key: newIdempotencyKey() };
    }

    this.busy.set(true);
    this.canRetry.set(false);
    this.stage.set('submitting');
    this.message.set(null);
    try {
      const receipt = await firstValueFrom(
        this.http.post<AppointmentReceipt>(
          '/api/appointments',
          { doctorId: doctor.id, serviceId: service.id, startAtUtc: slot.startAtUtc, verificationToken: this.token },
          { headers: new HttpHeaders({ 'Idempotency-Key': this.attempt.key }) },
        ),
      );
      this.token = null; // spent
      this.receipt.set(receipt);
      this.stage.set('done');
      this.booked.emit(receipt);
    } catch (error) {
      this.stage.set('ready');
      this.handleBookingError(problemOf(error));
    } finally {
      this.busy.set(false);
    }
  }

  protected changePhone(): void {
    this.challengeId = null;
    this.code.set('');
    this.codeError.set(null);
    this.message.set(null);
    this.stage.set('details');
  }

  private handleBookingError(problem: ReturnType<typeof problemOf>): void {
    const code = problem?.code ?? null;
    switch (code) {
      case 'booking.slot_unavailable':
      case 'booking.slot_not_bookable':
      case 'booking.date_in_past':
      case 'booking.date_beyond_booking_window':
        this.attempt = null;
        this.message.set({ kind: 'error', text: 'لم يعد هذا الوقت متاحًا. اختر وقتًا آخر من القائمة المحدّثة، ثم أكّد الحجز.' });
        this.slotTaken.emit();
        return;
      case 'booking.verification_required':
      case 'booking.verification_already_used':
        this.token = null;
        this.attempt = null;
        this.stage.set('details');
        this.message.set({ kind: 'error', text: 'انتهت صلاحية التحقق من رقم الهاتف. تحقّق من رقمك مرة أخرى للمتابعة.' });
        return;
      case 'booking.doctor_not_found':
      case 'booking.service_not_found':
      case 'booking.service_not_offered_by_doctor':
        this.attempt = null;
        this.message.set({ kind: 'error', text: 'لم تعد هذه الخدمة أو هذا الطبيب متاحَين للحجز. حدّث الصفحة واختر من جديد.' });
        return;
      case 'booking.booking_unavailable':
        this.message.set({ kind: 'error', text: 'الحجز الإلكتروني غير متاح حاليًا.' });
        return;
      default:
        // Network failure, 5xx or temporary conflict: nothing is assumed. Retrying reuses the same key, so the
        // server either replays the committed booking or completes it once.
        this.canRetry.set(true);
        this.message.set({
          kind: 'error',
          text:
            problem?.status === 429
              ? 'طلبات كثيرة خلال وقت قصير. انتظر قليلًا ثم أعد المحاولة.'
              : 'تعذّر إتمام الحجز. لم نتأكد من تسجيله، فأعد المحاولة: لن يُكرَّر الحجز.',
        });
    }
  }

  private otpSendError(code: string | null, status: number): string {
    switch (code) {
      case 'otp.invalid_phone':
        return 'رقم الهاتف غير صالح. اكتبه بالصيغة الدولية مع رمز الدولة.';
      case 'otp.resend_too_soon':
        return 'أُرسل رمز قبل قليل. انتظر حتى يمكنك طلب رمز جديد.';
      case 'otp.send_limit_reached':
      case 'rate_limit.exceeded':
        return 'طلبات كثيرة لهذا الرقم. حاول لاحقًا.';
      case 'otp.unavailable':
        return 'التحقق من رقم الهاتف غير متاح حاليًا.';
      default:
        return this.genericError(status);
    }
  }

  private genericError(status: number): string {
    return status === 0 ? 'تعذّر الاتصال. تحقّق من الاتصال وحاول مرة أخرى.' : 'حدث خطأ غير متوقع. حاول مرة أخرى.';
  }
}
