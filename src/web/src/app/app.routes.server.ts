import { RenderMode, ServerRoute } from '@angular/ssr';

/**
 * How each route is delivered (DEC-010, DEC-028). The build writes static HTML for the factual public pages only; no
 * server renders at runtime (`outputMode: "static"`). Pages that depend on a session or on live booking data are
 * rendered in the browser from index.csr.html, so nothing personal, private or time-sensitive is written into HTML.
 * Static hosting must serve index.csr.html for every other path.
 */
export const serverRoutes: ServerRoute[] = [
  { path: '', renderMode: RenderMode.Prerender },
  { path: 'doctor', renderMode: RenderMode.Prerender },
  // A static shell: the service catalog is requested in the browser and is never part of the HTML.
  { path: 'services', renderMode: RenderMode.Prerender },
  { path: 'contact', renderMode: RenderMode.Prerender },
  { path: 'privacy', renderMode: RenderMode.Prerender },
  { path: 'book', renderMode: RenderMode.Client },
  { path: 'manage-booking', renderMode: RenderMode.Client },
  { path: 'admin', renderMode: RenderMode.Client },
  { path: 'admin/**', renderMode: RenderMode.Client },
  { path: '**', renderMode: RenderMode.Client },
];
