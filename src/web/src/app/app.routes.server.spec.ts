import { RenderMode } from '@angular/ssr';
import { serverRoutes } from './app.routes.server';
import { PUBLIC_ROUTES } from './features/public/public.routes';

/** What is written into static HTML (DEC-010, DEC-028): only factual public pages, never booking or admin. */
describe('server routes', () => {
  const modeOf = (path: string) => serverRoutes.find((r) => r.path === path)?.renderMode;

  it('prerenders exactly the factual public pages and the static services shell', () => {
    const prerendered = serverRoutes.filter((r) => r.renderMode === RenderMode.Prerender).map((r) => r.path);
    expect(prerendered).toEqual(['', 'doctor', 'services', 'contact', 'privacy']);
  });

  it('renders booking, booking management, the admin portal and unknown URLs in the browser only', () => {
    for (const path of ['book', 'manage-booking', 'admin', 'admin/**', '**']) {
      expect(modeOf(path), path).toBe(RenderMode.Client);
    }
    expect(serverRoutes.some((r) => r.renderMode === RenderMode.Server)).toBe(false); // no server at runtime
  });

  it('has an explicit decision for every public page, so a new route cannot be prerendered by accident', () => {
    const pages = PUBLIC_ROUTES[0].children!.map((r) => r.path!).filter((path) => path !== '**');
    for (const path of pages) expect(modeOf(path), path).toBeDefined();
  });
});
