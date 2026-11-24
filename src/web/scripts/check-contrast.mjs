// Checks WCAG 2.2 contrast for the colour pairs the UI actually uses, reading values from
// src/styles/_tokens.scss so a re-skin is re-verified with: npm run check:contrast
// No dependencies. Exits with code 1 if any pair fails.
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const tokensPath = fileURLToPath(new URL('../src/styles/_tokens.scss', import.meta.url));
const source = readFileSync(tokensPath, 'utf8');

// First declaration of each custom property in the file (the :root block).
const declarations = new Map();
for (const [, name, value] of source.matchAll(/(--dc-[\w-]+)\s*:\s*([^;]+);/g)) {
  if (!declarations.has(name)) declarations.set(name, value.trim());
}

function resolve(name, seen = new Set()) {
  if (seen.has(name)) throw new Error(`circular token ${name}`);
  seen.add(name);
  const value = declarations.get(name);
  if (!value) throw new Error(`unknown token ${name}`);
  const ref = value.match(/^var\((--dc-[\w-]+)\)$/);
  if (ref) return resolve(ref[1], seen);
  if (!/^#[0-9a-f]{6}$/i.test(value)) throw new Error(`${name} is not a hex colour: ${value}`);
  return value;
}

function luminance(hex) {
  const [r, g, b] = [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16) / 255);
  const lin = (c) => (c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4);
  return 0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b);
}

function ratio(a, b) {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (hi + 0.05) / (lo + 0.05);
}

// [foreground token, background token, minimum ratio, where it is used]
const TEXT = 4.5; // WCAG AA, normal text
const UI = 3; // WCAG AA, non-text (control borders, focus indicators)
const pairs = [
  ['--dc-color-text', '--dc-color-page', TEXT, 'body text on page'],
  ['--dc-color-text', '--dc-color-surface', TEXT, 'body text on cards'],
  ['--dc-color-text-muted', '--dc-color-page', TEXT, 'secondary text on page'],
  ['--dc-color-text-muted', '--dc-color-surface', TEXT, 'secondary text on cards'],
  ['--dc-color-text-muted', '--dc-color-surface-muted', TEXT, 'neutral badge'],
  ['--dc-color-link', '--dc-color-surface', TEXT, 'links on cards'],
  ['--dc-color-link', '--dc-color-page', TEXT, 'links / eyebrows on page'],
  ['--dc-color-link-hover', '--dc-color-surface', TEXT, 'hovered links'],
  ['--dc-color-on-primary', '--dc-color-primary', TEXT, 'primary button'],
  ['--dc-color-on-primary', '--dc-color-primary-hover', TEXT, 'primary button hover'],
  ['--dc-color-heading', '--dc-color-surface', TEXT, 'secondary button'],
  ['--dc-color-text-on-highlight', '--dc-color-surface-highlight', TEXT, 'badges, icon tiles, active nav'],
  ['--dc-color-heading', '--dc-color-surface-highlight', TEXT, 'notice text'],
  ['--dc-color-text-inverse', '--dc-color-surface-inverse', TEXT, 'footer / CTA headings'],
  ['--dc-color-text-inverse-muted', '--dc-color-surface-inverse', TEXT, 'footer / CTA body text'],
  ['--dc-color-warning-text', '--dc-color-warning-surface', TEXT, 'preview banner and warning badge'],
  ['--dc-color-disabled-text', '--dc-color-disabled-surface', TEXT, 'disabled controls (exempt, kept readable)'],
  ['--dc-color-danger', '--dc-color-surface', TEXT, 'error text'],
  ['--dc-color-border-control', '--dc-color-surface', UI, 'form control borders'],
  ['--dc-color-focus', '--dc-color-surface', UI, 'focus ring on light surfaces'],
  ['--dc-color-focus', '--dc-color-page', UI, 'focus ring on page'],
  ['--dc-color-focus-inverse', '--dc-color-surface-inverse', UI, 'focus ring on navy'],
];

let failed = 0;
for (const [fg, bg, min, usage] of pairs) {
  const r = ratio(resolve(fg), resolve(bg));
  const ok = r >= min;
  if (!ok) failed++;
  console.log(`${ok ? 'PASS' : 'FAIL'}  ${r.toFixed(2).padStart(5)}:1  (min ${min})  ${fg} on ${bg}  - ${usage}`);
}

// Documented decorative-only colour: report, never used for text on light surfaces.
console.log(`INFO  ${ratio(resolve('--dc-brand-gold'), resolve('--dc-brand-white')).toFixed(2)}:1  gold on white - decorative only`);
console.log(`INFO  ${ratio(resolve('--dc-brand-teal'), resolve('--dc-brand-aqua')).toFixed(2)}:1  teal on aqua - below AA, so text on aqua uses --dc-brand-teal-deep`);

console.log(failed ? `\n${failed} pair(s) below the minimum.` : `\nAll ${pairs.length} pairs meet WCAG AA.`);
process.exit(failed ? 1 : 0);
