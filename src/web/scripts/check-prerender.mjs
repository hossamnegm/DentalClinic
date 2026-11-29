// Verifies the static pages of the production build (DEC-010, DEC-028): which pages are written to HTML, their
// language, titles, descriptions, headings and approved facts, and that nothing private, live, invented or external
// is in them. Run after a build: npm run build && npm run check:prerender
// No dependencies. Exits with code 1 if any check fails.
import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { join, relative, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

const web = fileURLToPath(new URL('..', import.meta.url));
const out = join(web, 'dist', 'dentalclinic-web', 'browser');
const profile = readFileSync(join(web, '..', '..', 'docs', 'CLINIC_PROFILE.md'), 'utf8');

const PRERENDERED = ['index.html', 'contact/index.html', 'doctor/index.html', 'privacy/index.html', 'services/index.html'];
const SHELL = 'index.csr.html';

let failures = 0;
const check = (ok, message) => {
  if (!ok) {
    failures++;
    console.log(`FAIL  ${message}`);
  }
};

if (!existsSync(out)) {
  console.log(`FAIL  ${out} does not exist: run "npm run build" first.`);
  process.exit(1);
}

/** The "Value" cell of a row of the profile's identity table. */
const field = (label) => profile.split(/\r?\n/).find((line) => line.startsWith(`| ${label} |`))?.split('|')[2].trim() ?? '';
const clinic = field('Clinic name (Arabic)');
const address = field('Address');
const map = field('Map');
const phones = ['Booking and inquiries phone', 'Emergencies and contact phone'].map((label) => {
  const [, number, e164] = /^(\d+) \(`(\+\d+)`\)/.exec(field(label)) ?? [];
  return { number, e164 };
});
const services = [...profile.matchAll(/^\| \d \| ([^|]+) \| \d+ \| \d+ \| NULL \|/gm)].map((m) => m[1].trim());
check(clinic && address && map && phones.every((p) => p.number) && services.length === 8, 'could not read the approved facts from docs/CLINIC_PROFILE.md');

const htmlFiles = (dir) =>
  readdirSync(dir, { withFileTypes: true }).flatMap((entry) =>
    entry.isDirectory() ? htmlFiles(join(dir, entry.name)) : entry.name.endsWith('.html') ? [join(dir, entry.name)] : [],
  );
const found = htmlFiles(out).map((file) => relative(out, file).split(sep).join('/')).sort();
const expected = [...PRERENDERED, SHELL].sort();
check(
  JSON.stringify(found) === JSON.stringify(expected),
  `HTML files must be exactly ${expected.join(', ')} (booking and admin are never prerendered); found ${found.join(', ')}`,
);

const read = (file) => (existsSync(join(out, file)) ? readFileSync(join(out, file), 'utf8') : '');
const all = (html, pattern) => [...html.matchAll(pattern)].map((m) => m[1]);
const meta = (html, key) => all(html, new RegExp(`<meta (?:name|property)="${key}" content="([^"]*)">`, 'g'));
const text = (fragment) => fragment.replace(/<[^>]+>/g, '').replace(/\s+/g, ' ').trim();

const titles = new Set();
const descriptions = new Set();
for (const file of PRERENDERED) {
  const html = read(file);
  const [title, ...moreTitles] = all(html, /<title>([^<]*)<\/title>/g);
  const [description, ...moreDescriptions] = meta(html, 'description');
  const headings = all(html, /<h1[^>]*>([\s\S]*?)<\/h1>/g).map(text);

  check(/<html lang="ar" dir="rtl"/.test(html), `${file}: <html lang="ar" dir="rtl"> missing`);
  check(title?.includes(clinic) && moreTitles.length === 0, `${file}: one <title> naming the clinic expected`);
  check(description && moreDescriptions.length === 0, `${file}: one meta description expected`);
  check(meta(html, 'og:title')[0] === title, `${file}: og:title must equal the title`);
  check(meta(html, 'og:description')[0] === description, `${file}: og:description must equal the description`);
  check(headings.length === 1 && headings[0].length > 0, `${file}: exactly one non-empty <h1> expected, found ${headings.length}`);
  check(!/rel="canonical"|og:url|og:image|twitter:image|application\/ld\+json/.test(html), `${file}: no canonical URL, page URL, share image or structured data is approved`);
  check(!/<meta name="robots"/.test(html), `${file}: public static pages must be indexable`);
  check(!html.includes('يُعلن قريبًا'), `${file}: placeholder text`);

  const external = all(html, /(?:src|href|action)="(https?:[^"]*|\/\/[^"]*)"/g).filter((url) => url !== map);
  check(external.length === 0, `${file}: cross-origin references ${external.join(', ')}`);
  check(!/<(iframe|img|form)\b/.test(html), `${file}: no embed, image or form is expected on a static page`);

  // Hydration annotations only: an HTTP response embedded in the page would show up as another transfer-state key.
  const state = /<script id="ng-state" type="application\/json">([\s\S]*?)<\/script>/.exec(html)?.[1];
  const keys = state ? Object.keys(JSON.parse(state)) : [];
  check(keys.every((key) => key.startsWith('__ng')), `${file}: transfer state must not carry data, found keys ${keys.join(', ')}`);

  for (const name of services) check(!html.includes(name), `${file}: a service name is written into static HTML (${name})`);

  titles.add(title);
  descriptions.add(description);
}
check(titles.size === PRERENDERED.length, 'titles must be unique across prerendered pages');
check(descriptions.size === PRERENDERED.length, 'descriptions must be unique across prerendered pages');

for (const file of ['index.html', 'contact/index.html']) {
  const html = read(file);
  check(html.includes(`>${address}</address>`), `${file}: approved address missing`);
  const mapTags = all(html, /(<a\b[^>]*>)/g).filter((tag) => tag.includes(`href="${map}"`));
  check(
    mapTags.length > 0 && mapTags.every((tag) => tag.includes('target="_blank"') && tag.includes('rel="noopener noreferrer"')),
    `${file}: safe map link missing`,
  );
  for (const { number, e164 } of phones) {
    check(html.includes(`href="tel:${e164}"`) && html.includes(number), `${file}: tel link for ${number} missing`);
  }
}
const doctor = read('doctor/index.html');
check(doctor.includes(field('Education')), 'doctor/index.html: approved qualification missing');

const shell = read(SHELL);
check(/<dc-root><\/dc-root>/.test(shell), `${SHELL}: the client-rendered shell must be empty`);
check(!/<h1|ng-state|dc-public-layout/.test(shell), `${SHELL}: the client-rendered shell must hold no page content`);
check(shell.includes(`<title>${clinic}</title>`), `${SHELL}: default title`);

console.log(
  failures
    ? `\n${failures} check(s) failed.`
    : `All static page checks passed: ${PRERENDERED.length} prerendered pages (${PRERENDERED.join(', ')}) and ${SHELL} for everything else.`,
);
process.exit(failures ? 1 : 0);
