# MVP-004 screenshots (Issue #12): booking confirmation on /book

These come from the real-browser journey (headless Chrome 158, viewport emulation) against a **fresh clone** of
commit `73989c074d9f48d34f6228d89dd9b2f98741a17d`:
- the clone's API ran in Development with the explicit test-transport opt-in, on a local PostgreSQL holding only
  **fictional** sample data;
- the OTP code was read from the loopback-only development inbox;
- no real message was sent.

| File | Shows |
| --- | --- |
| `journey-1-details-390/1280.png` | Time chosen; name and E.164 phone requested (only because the server reports online booking enabled) |
| `journey-2-code-390/1280.png` | Code step: LTR code field, resend countdown, "edit number" |
| `journey-3-receipt-390/1280.png` | After the server committed the booking: reference, time and time zone; selection locked |
| `journey-4-slot-taken-1280.png` | Another patient took the time meanwhile: honest 409 message, refreshed list, no receipt |

They can be removed before merge if the owner prefers not to keep binary files in the repository.
