# MVP-003 screenshots (Issue #10): patient slot selection on /book

Captured with headless Chrome 158, using viewport width emulation and deviceScaleFactor 1. They come from the
fresh-clone evidence run of commit `64cec9199497a8535c010cabc793fa780dee1a8c`:
- the clone's API ran in Development, with provisional availability settings and the dev database;
- the database held the **fictional** local sample data plus one dev-only block on 2026-11-29, 10:30–11:00
  Cairo time;
- the web app was served by `ng serve` with the API proxy.

| File | Shows |
| --- | --- |
| `book-selected-1280.png`, `-390`, `-320` | Service → doctor (auto-selected) → Sunday → 11:00 chosen. The summary shows "تأكيد الحجز غير متاح بعد" and a disabled button. 10:00/10:15 are absent because a 40-minute occupation would overlap the 10:30 block. |
| `book-empty-day-390.png` | A weekday without working hours: the honest empty state with a "next day" action. |

Nothing shown is real clinic data. No booking is made. They can be removed before merge if the owner
prefers not to keep binary files in the repository.
