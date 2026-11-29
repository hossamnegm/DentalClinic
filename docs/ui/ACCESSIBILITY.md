# UI accessibility and layout verification (MVP-UI-001, Issue #7)

Baseline target: WCAG 2.2 AA for the public site and the admin shell, Arabic RTL first, mobile first.
This document records what was checked, how, and what is still open. Re-run the checks after any UI change.

## Automated checks (run locally)

| Check | Command | What it proves |
| --- | --- | --- |
| Unit tests (Vitest + jsdom) | `npm run test:ci` in `src/web` | Routes and layouts; branded titles and metadata; one `h1` and no skipped heading levels on every route; no invented clinic facts or claims (prices, currencies, ratings, titles, 24-hour service); approved facts equal to `docs/CLINIC_PROFILE.md`; pages only read public APIs; skip link, menu and route-change focus; admin sections disabled and not links; re-branding through `BrandConfig`; phone shown LTR with `tel:` only for E.164. |
| Contrast | `npm run check:contrast` in `src/web` | 22 foreground/background token pairs meet WCAG AA (4.5:1 text, 3:1 non-text). |
| Production build | `npm run build` in `src/web` | No budget warnings. |
| Static pages | `npm run check:prerender` in `src/web` | The prerendered public pages: language and direction, unique titles and descriptions, one `h1`, approved facts, safe map link, no invented URL or image, no cross-origin reference, no API data; booking and admin never prerendered. |

## Browser checks (headless Chrome through the DevTools protocol)

These were run by the author with throwaway scripts (not committed). The results are in the PR.

- **Viewports:** 320, 390, 768 and 1280 px for `/`, `/book`, `/admin` and a 404 URL, plus the open mobile menus at
  390 px.
  - `document.scrollWidth` is never larger than the viewport, so there is no horizontal scrolling.
  - No visible element extends past the viewport.
  - Every link and enabled button is at least 44 px tall.
- **Keyboard:**
  - The full Tab order on `/`, `/book` and `/admin` at 1280 px follows the visual RTL order.
  - Every stop shows a focus ring of at least 2 px.
  - The skip link is the first stop, and Enter moves focus to `<main>` while the URL stays the same.
  - At 390 px, the menu toggle opens with Enter and the next Tab goes into the menu. Escape closes it and returns
    focus to the toggle.
- **Reduced motion:** with `prefers-reduced-motion: reduce`, the hero animation is `none`, `scroll-behavior` is
  `auto`, and transitions are effectively zero.
- **Future LTR:** switching `<html dir>` to `ltr` at runtime mirrors the layout (the logo moves from the right edge
  to the left) without horizontal scrolling.
- **In-page links:** `/#how-it-works` lands below the sticky header.

## Manual checklist (for reviewers)

Run `npm start` in `src/web`, then check:

- [ ] At 320, 390, 768 and ≥1280 px wide: no horizontal scrollbar on the public pages (`/`, `/doctor`,
      `/services`, `/contact`, `/privacy`, `/book`, `/manage-booking`), `/admin` and `/x`.
- [ ] Text reads right-to-left. Arrows on "صفحة الحجز" point left (forward in RTL).
- [ ] Tab from the address bar: the first stop is "تخطَّ إلى المحتوى". Enter moves to the content and the URL does
      not change.
- [ ] Every focused element has a clearly visible ring. Nothing can be focused while hidden.
- [ ] Public site below 1152 px (admin below 1024 px): the menu button opens and closes the menu. Escape closes it
      and focus returns to the button. Choosing a page closes it and focus moves to the new content.
- [ ] `/book`: every step works by keyboard. Tab reaches each group; arrow keys move between services, days
      and times; the selected card shows a focus ring.
- [ ] `/book`: the summary says "تأكيد الحجز غير متاح بعد" and the confirmation button is disabled. There is no
      phone or name field.
- [ ] `/book`: the status line (aria-live) announces loading, the number of free times, or "no times".
- [ ] `/admin` without a session goes to `/admin/login` (labelled fields, `autocomplete` username/current-password,
  errors in `role="alert"` linked with `aria-describedby`, one generic failure message). Signed in: the user name
  and "تسجيل الخروج" are in the top bar; upcoming sections are not links.
- [ ] `/admin/appointments`: the view toggle buttons expose `aria-pressed`; each week day heading is a button that
  opens that day; times are clinic-local with Latin digits and read left-to-right (`10:00 – 10:30`); phone numbers
  are LTR `tel:` links; loading, empty and error states are announced (`aria-live`, `role="alert"`).
- [ ] OS setting "reduce motion" on: in-page links jump without smooth scrolling.
- [ ] Browser zoom at 200%: content reflows with no overlap and no horizontal scrolling.
- [ ] A screen reader (NVDA, VoiceOver or TalkBack) announces landmarks, the menu button state and the page titles.

## Findings fixed in this change

- **Skip link:** on `main`, the skip link `href="#main-content"` resolved against `<base href="/">`, so on `/book`
  it navigated back to the home page. It now moves focus programmatically and keeps the URL.
- **Tap targets:** the old header and admin links were 21 to 34 px tall. All targets are now at least 44 px.
- **Teal on aqua:** at 4.36:1 it fails AA, so text on aqua uses the derived `--dc-brand-teal-deep` (6.66:1).
- **Gold accent:** 2.18:1 on white, so it is restricted to decoration.
- **Disabled text:** darkened to 4.63:1 so disabled controls stay readable, although WCAG exempts them.

## MVP-003 booking selection (Issue #10)

- **Structure:**
  - Each step is a `<fieldset>` with a `<legend>`.
  - Choices are native radio inputs styled as cards (`.dc-choice`), so the browser provides arrow-key
    navigation and the screen reader announces the group.
  - Times are grouped (morning / afternoon-evening) with `role="group"` and `aria-label`.
- **Status:** a visually hidden `aria-live="polite"` line announces loading, the number of free times or "none".
- **Errors:**
  - Error states use `role="alert"` and offer a retry.
  - The "not configured" (503) state is an honest empty state, with no retry loop and no fake slots.
- **Times:** shown in Latin digits inside `.dc-ltr`, with the clinic time zone stated under the list.

## MVP-004 booking confirmation (Issue #12)

- **Fields:** name, phone and code fields have visible labels. Errors are linked with `aria-describedby` and
  `aria-invalid`, and validation messages use `role="alert"`.
- **Phone and code inputs:** both use `dir="ltr"`, Latin digits and the right `inputmode` and `autocomplete`
  (`tel`, `one-time-code`).
- **Status and confirmation:** the status ("code sent", "verified") is `role="status"`. The confirm button sets
  `aria-busy` while sending and cannot be double-submitted.
- **Receipt:** the receipt is a `role="status"` region; the reference is LTR.
- **Tested:** keyboard flow and screen-reader announcements were not tested with assistive technology (see the
  gaps below). Layout was verified at 390 and 1280 px in Chrome.

## MVP-016 public website (Issue #34)

Checked in headless Chrome 158 against the production build, served with the `index.csr.html` fallback and the real
API (throwaway scripts, not committed; results in the PR):
- **Viewports:** 320, 390, 640 (200% of 1280), 768, 1024, 1152 and 1280 px on `/`, `/doctor`, `/services`,
  `/contact`, `/privacy`, `/book`, `/manage-booking` and a 404 URL: no horizontal overflow, nothing outside the
  viewport, every link, button and control at least 44 px tall except links inside a sentence. The admin top bar no
  longer overlaps its menu button on phones.
- **axe-core** (WCAG 2.0–2.2 A/AA and best practices) at 320, 390 and 1280 px on those pages: no violations.
- **Keyboard:** the skip link is first and moves focus to `<main>`; tab order follows the reading order with a visible
  focus ring; the phone menu opens with Enter, Tab enters it and Escape closes it and returns focus.
- **Route changes:** on the public site focus now moves to `<main>` after navigating to another page (not on first
  load or in-page anchors), closing the gap below for patients; the admin portal is unchanged.
- **Layout stability:** cumulative layout shift at most 0.001 while the booking state and catalog load.
- **Without JavaScript:** the prerendered pages show their heading, content and booking phone.
- **Left-to-right switch:** `<html dir="ltr">` at runtime mirrors the new pages without overflow.

## Known gaps and remaining issues

- **No assistive-technology testing.** No screen reader (NVDA, JAWS, VoiceOver, TalkBack) was used; the axe audit above
  covers the public pages only. Real phones were not tested; widths were emulated in Chrome. Firefox and Safari were
  not tested.
- **Route changes (admin portal):** after an in-app navigation, focus stays on the clicked link and the new page is not
  announced. Moving focus to the new content is a follow-up.
- **Browser support:** `:dir(rtl)` (arrow mirroring) and `color-mix()` (shadows and tints) need current browsers
  (Chrome 120+, Safari 16.4+, Firefox 113+). Older browsers keep working, but with an unmirrored arrow and plain
  shadows.
- **Fonts:** the UI uses system fonts with Arabic coverage, so Arabic rendering differs by OS. A licensed,
  self-hosted Arabic font is a pending owner decision.
- **Decorative gradients:** the hero background gradients use physical positions. They are decorative and do not
  affect reading order or layout in LTR.
- **Copy:** the public pages hold approved facts and plain instructions; final marketing copy, the privacy notice,
  the logo and photography await approval (docs/CLINIC_PROFILE.md).
