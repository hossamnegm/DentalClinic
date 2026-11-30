import { ApplicationConfig, provideBrowserGlobalErrorListeners } from '@angular/core';
import { provideHttpClient, withFetch, withInterceptors } from '@angular/common/http';
import { provideClientHydration, withEventReplay, withNoHttpTransferCache } from '@angular/platform-browser';
import { provideRouter, withComponentInputBinding, withInMemoryScrolling } from '@angular/router';
import { provideBrand } from './core/brand/provide-brand';
import { routes } from './app.routes';
import { adminHttpInterceptor } from './features/admin/auth/admin-auth';

export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    provideRouter(
      routes,
      withComponentInputBinding(),
      // In-page links such as "/#how-it-works" scroll to their section; new pages start at the top.
      withInMemoryScrolling({ anchorScrolling: 'enabled', scrollPositionRestoration: 'enabled' }),
    ),
    // Clinic name, contact details and branded document titles (core/brand/brand.config.ts).
    provideBrand(),
    // API calls use relative URLs (/api/...). In development `ng serve` proxies them to the backend (proxy.conf.json).
    // Same origin: the browser sends the HttpOnly admin cookie itself; the interceptor adds the in-memory CSRF token
    // to admin writes and turns an admin 401 into "session ended".
    provideHttpClient(withFetch(), withInterceptors([adminHttpInterceptor])),
    // Prerendered public pages are reused in the browser (DEC-010), and clicks made before that finishes are replayed.
    // No HTTP response is ever carried in the HTML: API data is always requested fresh by the browser.
    provideClientHydration(withEventReplay(), withNoHttpTransferCache()),
  ],
};
