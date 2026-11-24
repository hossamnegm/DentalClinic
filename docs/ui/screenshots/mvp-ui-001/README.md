# MVP-UI-001 screenshots (Issue #7)

Captured with headless Chrome 158, with viewport width emulation and `deviceScaleFactor` 1.

- `after/`: production build (`ng serve --configuration production`) of a fresh clone of commit
  `187514548eb2ed0906986da49f0a923d41f8b58d`. The commit that adds this folder changes no application code.
  - Pages are `home`, `book`, `admin` and `notfound`, each at 320, 390, 768 and 1280 px.
  - `*-menu-390.png` shows the mobile menu open.
  - `home-1280-ltr-flip.png` shows the home page after switching `<html dir>` to `ltr` at runtime. It demonstrates
    the logical-property layout and is **not** an English version.
- `before/`: `main` at `3ed2fa6`, before this change.

These are review evidence for the Draft PR. They can be removed before merge if the owner prefers not to keep
binary files in the repository.
