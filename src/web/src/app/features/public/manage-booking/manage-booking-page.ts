import { HttpClient, HttpHeaders, httpResource } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { CallLink } from '../../../shared/ui/call-link/call-link';
import { Icon } from '../../../shared/ui/icon/icon';
import { SectionHeading } from '../../../shared/ui/section-heading/section-heading';
import {
  BookingCapabilities,
  E164_PATTERN,
  OtpSendResponse,
  formatLongDate,
  formatMinutes,
  localTime,
  newIdempotencyKey,
  normalizePhone,
  problemOf,
} from '../booking/booking-api';
import {
  ManagedBooking,
  ManagementVerifyResponse,
  PatientCancellationResult,
  REFERENCE_PATTERN,
  STATUS_LABEL,
  normalizeReference,
} from './manage-booking-api';

type Stage = 'identify' | 'code' | 'booking' | 'confirm' | 'done';
type Message = { kind: 'error' | 'info'; text: string };

/**
 * Patient self-service for ONE booking (MVP-009, DEC-022): booking reference + phone → OTP → that booking only →
 * optional cancellation with explicit confirmation → the server-confirmed result. No rescheduling, no profile edits.
 *
 * Rules:
 * - Reference, phone, code and the management token never go into the URL, storage or cookies; the token lives in this
 *   component only and is dropped on reset and on destroy (navigation away).
 * - Whether cancellation is possible comes from the server (its clock, the six-hour rule); the browser clock is never
 *   the authority.
 * - Every request carries a generation number: an answer to a superseded request is ignored, and buttons are disabled
 *   while busy, so no duplicate or stale result can show.
 * - "Cancelled" is shown only from the server's committed answer. A cancellation attempt keeps its Idempotency-Key
 *   for a retry after a network or temporary failure, so a retry can never cancel twice.
 */
@Component({
  selector: 'dc-manage-booking-page',
  imports: [RouterLink, CallLink, Icon, SectionHeading],
  templateUrl: './manage-booking-page.html',
  styleUrl: './manage-booking-page.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ManageBookingPage {
  private readonly http = inject(HttpClient);

  protected readonly capabilities = httpResource<BookingCapabilities>(() => '/api/booking/capabilities');
  protected readonly available = computed(() => this.capabilities.hasValue() && this.capabilities.value().manageBooking === true);

  protected readonly stage = signal<Stage>('identify');
  protected readonly busy = signal(false);
  protected readonly message = signal<Message | null>(null);

  protected readonly reference = signal('');
  protected readonly phone = signal('');
  protected readonly code = signal('');
  protected readonly referenceError = signal<string | null>(null);
  protected readonly phoneError = signal<string | null>(null);
  protected readonly codeError = signal<string | null>(null);

  protected readonly booking = signal<ManagedBooking | null>(null);
  protected readonly result = signal<PatientCancellationResult | null>(null);
  protected readonly canRetryCancel = signal(false);

  private challengeId: string | null = null;
  private token: string | null = null;
  /** The reference the current token was issued for (the token is bound to it on the server). */
  private verifiedReference: string | null = null;
  private cancelAttempt: { version: number; key: string } | null = null;
  private generation = 0;

  private readonly resendAt = signal(0);
  private readonly tick = signal(Date.now());
  protected readonly resendIn = computed(() => Math.max(0, Math.ceil((this.resendAt() - this.tick()) / 1000)));

  protected readonly format = { formatLongDate, formatMinutes, localTime };
  protected readonly statusLabel = STATUS_LABEL;

  constructor() {
    const timer = setInterval(() => this.tick.set(Date.now()), 1000);
    inject(DestroyRef).onDestroy(() => {
      clearInterval(timer);
      this.forget();
    });
  }

  protected async sendCode(): Promise<void> {
    if (this.busy() || !this.available()) return;
    const reference = normalizeReference(this.reference());
    const phone = normalizePhone(this.phone());
    this.referenceError.set(REFERENCE_PATTERN.test(reference) ? null : 'اكتب رقم الحجز كما ظهر في التأكيد، مثل DC-7KQ2M-X9D4P.');
    this.phoneError.set(E164_PATTERN.test(phone) ? null : 'اكتب الرقم بالصيغة الدولية: + ثم رمز الدولة ثم الرقم، بأرقام لاتينية.');
    if (this.referenceError() || this.phoneError()) return;

    this.reference.set(reference);
    this.phone.set(phone);
    const run = this.begin();
    try {
      const sent = await firstValueFrom(this.http.post<OtpSendResponse>('/api/otp/send', { phone }));
      if (run !== this.generation) return;
      this.challengeId = sent.challengeId;
      this.resendAt.set(Date.now() + sent.resendAfterSeconds * 1000);
      this.code.set('');
      this.codeError.set(null);
      this.stage.set('code');
      this.message.set({ kind: 'info', text: 'إن كان الرقم صحيحًا فسيصلك رمز تحقق خلال لحظات.' });
    } catch (error) {
      if (run !== this.generation) return;
      const problem = problemOf(error);
      if (problem?.retryAfterSeconds) this.resendAt.set(Date.now() + problem.retryAfterSeconds * 1000);
      this.message.set({ kind: 'error', text: this.sendError(problem?.code ?? null, problem?.status ?? 0) });
    } finally {
      this.end(run);
    }
  }

  protected async verifyCode(): Promise<void> {
    if (this.busy() || !this.challengeId) return;
    const code = this.code().trim();
    if (!/^\d{6}$/.test(code)) {
      this.codeError.set('اكتب الرمز المكوّن من 6 أرقام.');
      return;
    }

    const reference = this.reference();
    const run = this.begin();
    this.codeError.set(null);
    try {
      const verified = await firstValueFrom(
        this.http.post<ManagementVerifyResponse>('/api/otp/verify-management', {
          challengeId: this.challengeId,
          code,
          bookingReference: reference,
        }),
      );
      if (run !== this.generation) return;
      this.challengeId = null;
      this.code.set('');
      this.token = verified.managementToken;
      this.verifiedReference = reference;
      await this.load(run);
    } catch (error) {
      if (run !== this.generation) return;
      const problem = problemOf(error);
      if (problem?.code === 'otp.code_incorrect') {
        this.codeError.set(`الرمز غير صحيح. المحاولات المتبقية: ${problem.attemptsRemaining ?? 0}.`);
      } else if (problem?.code === 'otp.challenge_unavailable') {
        this.challengeId = null;
        this.codeError.set('انتهت صلاحية هذا الرمز أو استُخدم أو أُغلق بعد محاولات كثيرة. اطلب رمزًا جديدًا.');
      } else if (problem?.code === 'otp.unavailable') {
        this.message.set({ kind: 'error', text: 'التحقق من رقم الهاتف غير متاح حاليًا.' });
      } else {
        this.message.set({ kind: 'error', text: this.genericError(problem?.status ?? 0) });
      }
    } finally {
      this.end(run);
    }
  }

  /** Reloads the booking with the current token (after a conflict, or on request). */
  protected async refresh(): Promise<void> {
    if (this.busy() || !this.token) return;
    const run = this.begin();
    try {
      await this.load(run);
    } finally {
      this.end(run);
    }
  }

  protected askToCancel(): void {
    if (!this.booking()?.canCancel || this.busy()) return;
    this.message.set(null);
    this.stage.set('confirm');
  }

  protected keepBooking(): void {
    if (this.busy()) return;
    this.cancelAttempt = null;
    this.canRetryCancel.set(false);
    this.stage.set('booking');
  }

  protected async cancel(): Promise<void> {
    const booking = this.booking();
    if (this.busy() || !booking?.canCancel || !this.token || !this.verifiedReference) return;
    if (this.cancelAttempt?.version !== booking.version) {
      this.cancelAttempt = { version: booking.version, key: newIdempotencyKey() };
    }

    const run = this.begin();
    this.canRetryCancel.set(false);
    try {
      const result = await firstValueFrom(
        this.http.post<PatientCancellationResult>(
          '/api/manage-booking/cancel',
          { reference: this.verifiedReference, managementToken: this.token, expectedVersion: booking.version },
          { headers: new HttpHeaders({ 'Idempotency-Key': this.cancelAttempt.key }) },
        ),
      );
      if (run !== this.generation) return;
      this.cancelAttempt = null;
      if (result.status !== 'cancelled' || result.reference !== booking.reference) {
        // Never claim a cancellation the server did not report.
        this.message.set({ kind: 'error', text: 'لم نتمكن من تأكيد الإلغاء. أعد تحميل الحجز للتحقق من حالته.' });
        this.stage.set('booking');
        return;
      }

      this.result.set(result);
      this.booking.set(null);
      this.token = null; // nothing left to do with it
      this.stage.set('done');
    } catch (error) {
      if (run !== this.generation) return;
      await this.handleCancelError(run, problemOf(error));
    } finally {
      this.end(run);
    }
  }

  protected changeDetails(): void {
    this.generation++;
    this.busy.set(false);
    this.challengeId = null;
    this.code.set('');
    this.codeError.set(null);
    this.message.set(null);
    this.stage.set('identify');
  }

  /** Clears everything, including the token and the entered reference and phone. */
  protected startOver(): void {
    this.forget();
    this.reference.set('');
    this.phone.set('');
    this.referenceError.set(null);
    this.phoneError.set(null);
    this.message.set(null);
    this.stage.set('identify');
  }

  private async load(run: number): Promise<void> {
    try {
      const booking = await firstValueFrom(
        this.http.post<ManagedBooking>('/api/manage-booking/lookup', { reference: this.verifiedReference, managementToken: this.token }),
      );
      if (run !== this.generation) return;
      this.booking.set(booking);
      this.stage.set('booking');
    } catch (error) {
      if (run !== this.generation) return;
      const problem = problemOf(error);
      switch (problem?.code) {
        case 'booking.manage_booking_not_found':
          this.dropVerification();
          this.message.set({
            kind: 'error',
            text: 'لم نجد حجزًا بهذا الرقم مرتبطًا برقم الهاتف الذي تحقّقت منه. راجع رقم الحجز ورقم الهاتف ثم حاول مجددًا.',
          });
          return;
        case 'booking.manage_verification_required':
          this.dropVerification();
          this.message.set({ kind: 'error', text: 'انتهت صلاحية التحقق. اطلب رمزًا جديدًا للمتابعة.' });
          return;
        case 'booking.self_service_unavailable':
          this.dropVerification();
          this.message.set({ kind: 'error', text: 'إدارة الحجز عبر الموقع غير متاحة حاليًا.' });
          return;
        default:
          // Keep the token: "إعادة التحميل" retries the same lookup.
          this.message.set({ kind: 'error', text: this.genericError(problem?.status ?? 0) });
          if (!this.booking()) this.stage.set('booking');
      }
    }
  }

  private async handleCancelError(run: number, problem: ReturnType<typeof problemOf>): Promise<void> {
    const reloadWith = async (text: string) => {
      this.cancelAttempt = null;
      await this.load(run);
      if (run !== this.generation) return;
      if (this.token) this.message.set({ kind: 'error', text });
    };

    switch (problem?.code) {
      case 'booking.appointment_version_mismatch':
        return reloadWith('تغيّر هذا الموعد بعد عرضه (ربما عدّلته العيادة). راجع التفاصيل المحدّثة قبل أي إجراء.');
      case 'booking.appointment_already_cancelled':
        return reloadWith('هذا الموعد ملغى بالفعل.');
      case 'booking.patient_cancellation_not_allowed':
        return reloadWith('لم يعد إلغاء هذا الموعد عبر الموقع ممكنًا بسبب حالته الحالية. تواصل مع العيادة.');
      case 'booking.cancellation_notice_passed':
        return reloadWith(`انتهت مهلة الإلغاء عبر الموقع (قبل الموعد بـ ${this.booking()?.minimumNoticeHours ?? 6} ساعات على الأقل). تواصل مع العيادة.`);
      case 'booking.manage_verification_required':
      case 'booking.manage_booking_not_found':
        this.cancelAttempt = null;
        this.dropVerification();
        this.message.set({ kind: 'error', text: 'انتهت صلاحية التحقق قبل الإلغاء، ولم يُلغَ الموعد. تحقّق من رقمك مرة أخرى.' });
        return;
      case 'booking.self_service_unavailable':
        this.stage.set('booking');
        this.message.set({ kind: 'error', text: 'إدارة الحجز عبر الموقع غير متاحة حاليًا، ولم يُلغَ الموعد.' });
        return;
      default:
        // Network failure, 5xx, 429 or a temporary conflict: nothing is assumed. A retry reuses the same key, so the
        // server either replays the committed cancellation or performs it once.
        this.canRetryCancel.set(true);
        this.stage.set('confirm');
        this.message.set({
          kind: 'error',
          text:
            problem?.status === 429
              ? 'طلبات كثيرة خلال وقت قصير. انتظر قليلًا ثم أعد المحاولة.'
              : 'تعذّر إتمام الإلغاء ولم نتأكد من تسجيله. أعد المحاولة: لن يُلغى الموعد مرتين.',
        });
    }
  }

  private dropVerification(): void {
    this.token = null;
    this.verifiedReference = null;
    this.booking.set(null);
    this.cancelAttempt = null;
    this.canRetryCancel.set(false);
    this.stage.set('identify');
  }

  private forget(): void {
    this.generation++;
    this.busy.set(false);
    this.challengeId = null;
    this.code.set('');
    this.codeError.set(null);
    this.dropVerification();
    this.result.set(null);
  }

  private begin(): number {
    this.busy.set(true);
    this.message.set(null);
    return ++this.generation;
  }

  private end(run: number): void {
    if (run === this.generation) this.busy.set(false);
  }

  private sendError(code: string | null, status: number): string {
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
    if (status === 429) return 'طلبات كثيرة خلال وقت قصير. انتظر قليلًا ثم حاول مرة أخرى.';
    return status === 0 ? 'تعذّر الاتصال. تحقّق من الاتصال وحاول مرة أخرى.' : 'حدث خطأ غير متوقع. حاول مرة أخرى.';
  }
}
