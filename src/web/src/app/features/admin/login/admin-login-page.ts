import { ChangeDetectionStrategy, Component, ElementRef, inject, input, signal, viewChild } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { BrandLogo } from '../../../shared/ui/brand-logo/brand-logo';
import { Icon } from '../../../shared/ui/icon/icon';
import { AdminAuth, LoginOutcome, safeAdminReturnUrl } from '../auth/admin-auth';

const MESSAGES: Record<Exclude<LoginOutcome, 'ok'>, string> = {
  // One message for unknown user, wrong password, locked or disabled account (the server does not say which).
  invalid: 'اسم المستخدم أو كلمة المرور غير صحيحة، أو أن تسجيل الدخول متوقف مؤقتًا لهذا الحساب. حاول مرة أخرى لاحقًا.',
  rate_limited: 'محاولات كثيرة خلال وقت قصير. انتظر دقيقة ثم حاول مرة أخرى.',
  rejected: 'تعذّر التحقق من أمان الطلب. أعد تحميل الصفحة ثم حاول مرة أخرى.',
  unavailable: 'تعذّر الاتصال بالخادم. تحقّق من الاتصال ثم حاول مرة أخرى.',
};

/**
 * /admin/login: staff sign-in. No registration and no password recovery here: accounts are created and reset only by
 * the clinic owner with the server-side CLI (DEC-018). The password is held only in the input until submitted.
 */
@Component({
  selector: 'dc-admin-login-page',
  imports: [BrandLogo, Icon, RouterLink],
  template: `
    <main class="page" id="admin-login-main">
      <section class="card dc-card" aria-labelledby="login-title">
        <dc-brand-logo [markSize]="40" caption="لوحة الإدارة" class="logo" />
        <div class="intro">
          <h1 id="login-title">تسجيل دخول الإدارة</h1>
          <p>هذه الصفحة مخصّصة لفريق العيادة فقط.</p>
        </div>

        @if (auth.sessionExpired()) {
          <p class="dc-notice" role="status">
            <dc-icon name="clock" [size]="20" />
            <span>انتهت جلستك أو أُنهيت. سجّل الدخول مرة أخرى للمتابعة.</span>
          </p>
        }

        @if (error()) {
          <p class="dc-notice dc-notice--warning" role="alert" id="login-error">
            <dc-icon name="info" [size]="20" />
            <span>{{ error() }}</span>
          </p>
        }

        <form class="form" (submit)="submit($event)" novalidate [attr.aria-busy]="busy()">
          <div class="dc-field">
            <label class="dc-label" for="admin-username">اسم المستخدم</label>
            <input
              #username
              id="admin-username"
              name="username"
              class="dc-input dc-ltr"
              dir="ltr"
              type="text"
              autocomplete="username"
              autocapitalize="none"
              spellcheck="false"
              maxlength="64"
              required
              [attr.aria-invalid]="error() ? true : null"
              [attr.aria-describedby]="error() ? 'login-error' : null"
            />
          </div>

          <div class="dc-field">
            <label class="dc-label" for="admin-password">كلمة المرور</label>
            <div class="password">
              <input
                #password
                id="admin-password"
                name="password"
                class="dc-input dc-ltr"
                dir="ltr"
                [type]="showPassword() ? 'text' : 'password'"
                autocomplete="current-password"
                maxlength="128"
                required
                [attr.aria-invalid]="error() ? true : null"
                [attr.aria-describedby]="error() ? 'login-error' : null"
              />
              <button
                type="button"
                class="dc-btn dc-btn--ghost password__toggle"
                [attr.aria-pressed]="showPassword()"
                (click)="showPassword.set(!showPassword())"
              >
                {{ showPassword() ? 'إخفاء' : 'إظهار' }}
                <span class="dc-visually-hidden">كلمة المرور</span>
              </button>
            </div>
          </div>

          <button type="submit" class="dc-btn dc-btn--primary dc-btn--block dc-btn--lg" [disabled]="busy()">
            <dc-icon name="lock" [size]="20" />
            {{ busy() ? 'جارٍ تسجيل الدخول…' : 'تسجيل الدخول' }}
          </button>
        </form>

        <p class="help">
          لا يوجد تسجيل ذاتي. لإنشاء حساب أو إعادة تعيين كلمة المرور تواصل مع مالك العيادة.
        </p>
        <a class="dc-link back" routerLink="/">العودة إلى الموقع العام</a>
      </section>
    </main>
  `,
  styles: `
    :host {
      display: block;
      min-block-size: 100dvh;
      background: var(--dc-color-page);
    }
    .page {
      display: grid;
      place-items: center;
      min-block-size: 100dvh;
      padding: var(--dc-space-6) var(--dc-gutter);
    }
    .card {
      display: grid;
      gap: var(--dc-space-5);
      inline-size: min(100%, 27rem);
      padding: var(--dc-space-6) var(--dc-space-5);
      box-shadow: var(--dc-shadow-md);

      @media (min-width: 30rem) {
        padding: var(--dc-space-7) var(--dc-space-6);
      }
    }
    .intro {
      display: grid;
      gap: var(--dc-space-1);

      h1 {
        font-size: var(--dc-text-h3);
      }
      p {
        color: var(--dc-color-text-muted);
      }
    }
    .form {
      display: grid;
      gap: var(--dc-space-4);
    }
    .password {
      display: flex;
      gap: var(--dc-space-2);

      .dc-input {
        flex: 1;
        min-inline-size: 0;
      }
    }
    .password__toggle {
      flex: none;
      min-inline-size: 4.5rem;
    }
    .help {
      color: var(--dc-color-text-muted);
      font-size: var(--dc-text-sm);
    }
    .back {
      justify-self: start;
      font-size: var(--dc-text-sm);
    }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminLoginPage {
  protected readonly auth = inject(AdminAuth);
  private readonly router = inject(Router);

  /** ?returnUrl= from the guard; only /admin paths are honoured. */
  readonly returnUrl = input<string | undefined>();

  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly showPassword = signal(false);

  private readonly usernameInput = viewChild.required<ElementRef<HTMLInputElement>>('username');
  private readonly passwordInput = viewChild.required<ElementRef<HTMLInputElement>>('password');

  protected async submit(event: Event): Promise<void> {
    event.preventDefault();
    if (this.busy()) return;
    const username = this.usernameInput().nativeElement.value.trim();
    const passwordField = this.passwordInput().nativeElement;
    if (!username || !passwordField.value) {
      this.error.set('أدخل اسم المستخدم وكلمة المرور.');
      (username ? passwordField : this.usernameInput().nativeElement).focus();
      return;
    }

    this.busy.set(true);
    this.error.set(null);
    const outcome = await this.auth.login(username, passwordField.value);
    passwordField.value = ''; // never keep the password around after an attempt
    this.busy.set(false);
    if (outcome === 'ok') {
      await this.router.navigateByUrl(safeAdminReturnUrl(this.returnUrl()), { replaceUrl: true });
      return;
    }

    this.error.set(MESSAGES[outcome]);
    passwordField.focus();
  }
}
