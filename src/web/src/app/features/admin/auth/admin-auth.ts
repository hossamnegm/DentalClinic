import { HttpClient, HttpErrorResponse, HttpEvent, HttpInterceptorFn } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { CanActivateFn, Router, UrlTree } from '@angular/router';
import { Observable, catchError, firstValueFrom, from, switchMap, throwError } from 'rxjs';

/** GET /api/admin/auth/me and POST /api/admin/auth/login (200). */
export interface AdminSession {
  readonly username: string;
  readonly displayName: string;
  readonly roles: readonly string[];
  readonly sessionExpiresAtUtc: string;
}

export type LoginOutcome = 'ok' | 'invalid' | 'rate_limited' | 'rejected' | 'unavailable';

export const ADMIN_API = '/api/admin';
const CSRF_HEADER = 'X-CSRF-TOKEN';
const ME_URL = `${ADMIN_API}/auth/me`;
const LOGIN_URL = `${ADMIN_API}/auth/login`;
const LOGOUT_URL = `${ADMIN_API}/auth/logout`;
const CSRF_URL = `${ADMIN_API}/auth/csrf`;

/** Only same-app admin paths are accepted as a post-login destination (no open redirect). */
export function safeAdminReturnUrl(value: string | null | undefined): string {
  if (!value || !value.startsWith('/admin') || value.startsWith('//') || value.startsWith('/admin/login')) return '/admin';
  return /^\/admin(\/[\w\-/?=&.%]*)?$/.test(value) ? value : '/admin';
}

/**
 * Admin session state for the UI (DEC-018). The session itself is an HttpOnly cookie the app cannot read; this
 * service only knows WHO is signed in, as reported by the server. The anti-forgery request token lives in memory only
 * (never localStorage/sessionStorage/IndexedDB) and is fetched again after login, because it is bound to the identity.
 * The UI guard is a convenience: every admin API enforces authorization on the server.
 */
@Injectable({ providedIn: 'root' })
export class AdminAuth {
  private readonly http = inject(HttpClient);
  private readonly router = inject(Router);

  private readonly sessionState = signal<AdminSession | null>(null);
  private readonly checked = signal(false);
  private csrfToken: string | null = null;
  private pendingCsrf: Promise<string> | null = null;
  private pendingCheck: Promise<boolean> | null = null;

  readonly session = this.sessionState.asReadonly();
  readonly signedIn = computed(() => this.sessionState() !== null);
  /** Set when the server ended the session (expiry, revocation); shown once on the login page. */
  readonly sessionExpired = signal(false);

  /** Asks the server once per app load (or after a sign-out) whether the cookie is a valid admin session. */
  ensureSession(): Promise<boolean> {
    if (this.checked()) return Promise.resolve(this.signedIn());
    this.pendingCheck ??= firstValueFrom(this.http.get<AdminSession>(ME_URL))
      .then((session) => {
        this.sessionState.set(session);
        return true;
      })
      .catch(() => {
        this.sessionState.set(null);
        return false;
      })
      .finally(() => {
        this.checked.set(true);
        this.pendingCheck = null;
      });
    return this.pendingCheck;
  }

  async login(username: string, password: string): Promise<LoginOutcome> {
    try {
      await this.refreshCsrfToken();
      const session = await firstValueFrom(this.http.post<AdminSession>(LOGIN_URL, { username, password }));
      this.sessionState.set(session);
      this.checked.set(true);
      this.sessionExpired.set(false);
      this.csrfToken = null; // the pre-login token belongs to the anonymous identity
      await this.refreshCsrfToken().catch(() => undefined);
      return 'ok';
    } catch (error) {
      const status = error instanceof HttpErrorResponse ? error.status : 0;
      if (status === 401 || status === 400) return 'invalid';
      if (status === 429) return 'rate_limited';
      if (status === 403) {
        this.csrfToken = null;
        return 'rejected';
      }
      return 'unavailable';
    }
  }

  /** Revokes the server session, then forgets everything private held in memory, whatever the server answered. */
  async logout(): Promise<void> {
    try {
      if (!this.csrfToken) await this.refreshCsrfToken();
      await firstValueFrom(this.http.post(LOGOUT_URL, null));
    } catch {
      // The cookie may already be invalid; local cleanup below still happens.
    } finally {
      this.clear();
      await this.router.navigateByUrl('/admin/login', { replaceUrl: true });
    }
  }

  /** Called when any admin API answers 401: the session ended on the server. */
  handleSessionEnded(): void {
    if (!this.signedIn() && this.checked()) return;
    const returnUrl = safeAdminReturnUrl(this.router.url);
    this.clear();
    this.sessionExpired.set(true);
    void this.router.navigate(['/admin/login'], { queryParams: { returnUrl }, replaceUrl: true });
  }

  /** The in-memory anti-forgery request token for state-changing admin requests. */
  currentCsrfToken(): string | null {
    return this.csrfToken;
  }

  /**
   * The token for a state-changing admin call, fetched when absent (e.g. after a full page reload the session cookie
   * survives but this in-memory token does not). Concurrent callers share one fetch.
   */
  ensureCsrfToken(): Promise<string> {
    if (this.csrfToken) return Promise.resolve(this.csrfToken);
    this.pendingCsrf ??= this.refreshCsrfToken()
      .then(() => this.csrfToken!)
      .finally(() => (this.pendingCsrf = null));
    return this.pendingCsrf;
  }

  private async refreshCsrfToken(): Promise<void> {
    const response = await firstValueFrom(this.http.get<{ token: string }>(CSRF_URL));
    this.csrfToken = response.token;
  }

  private clear(): void {
    this.sessionState.set(null);
    this.csrfToken = null;
    this.checked.set(true);
  }
}

/**
 * Admin API requests: state-changing calls carry the in-memory anti-forgery token; a 401 from any admin data call
 * means the session ended, so the app signs out locally and returns to the login page. Same-origin only: the browser
 * sends the HttpOnly cookie itself, nothing is ever attached to other origins.
 */
export const adminHttpInterceptor: HttpInterceptorFn = (request, next) => {
  if (!request.url.startsWith(ADMIN_API)) return next(request);
  const auth = inject(AdminAuth);
  const passive = request.url === ME_URL || request.url === LOGIN_URL || request.url === LOGOUT_URL || request.url === CSRF_URL;
  const writes = request.method !== 'GET' && request.method !== 'HEAD';
  const token = auth.currentCsrfToken();
  // Writes always carry the token; when it is missing (page reload) fetch it first. Login/logout manage their own.
  const outgoing: Observable<HttpEvent<unknown>> =
    !writes
      ? next(request)
      : token || passive
        ? next(token ? request.clone({ setHeaders: { [CSRF_HEADER]: token } }) : request)
        : from(auth.ensureCsrfToken()).pipe(switchMap((fresh) => next(request.clone({ setHeaders: { [CSRF_HEADER]: fresh } }))));
  return outgoing.pipe(
    catchError((error: unknown) => {
      if (!passive && error instanceof HttpErrorResponse && error.status === 401) auth.handleSessionEnded();
      return throwError(() => error);
    }),
  );
};

/** UX guard for /admin and every child. The server enforces authorization regardless. */
export const adminAuthGuard: CanActivateFn = async (_route, state): Promise<boolean | UrlTree> => {
  const auth = inject(AdminAuth);
  const router = inject(Router);
  if (await auth.ensureSession()) return true;
  return router.createUrlTree(['/admin/login'], { queryParams: { returnUrl: safeAdminReturnUrl(state.url) } });
};

/** The login page is pointless when already signed in. */
export const adminLoginGuard: CanActivateFn = async (): Promise<boolean | UrlTree> => {
  const auth = inject(AdminAuth);
  const router = inject(Router); // inject before awaiting: the injection context ends at the first await
  return (await auth.ensureSession()) ? router.createUrlTree(['/admin']) : true;
};
