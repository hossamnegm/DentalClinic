# Patients module

**Owns:** patient contact and verified identity (see [docs/ARCHITECTURE.md](../../../../docs/ARCHITECTURE.md#module-boundaries)).

**Status (MVP-004):**
- phone verification by OTP: `POST /api/otp/send` and `POST /api/otp/verify`;
- verification proofs;
- the `patients` schema.

There is no patient search, lookup, profile or admin endpoint.

## Rules
- References `DentalClinic.BuildingBlocks`, `DentalClinic.Modules.Patients.Contracts` (its own) and
  `DentalClinic.Modules.Notifications.Contracts` (the OTP transport). No other module's implementation.
- Other modules use `Patients.Contracts` only:
  - `IPatientVerification` resolves a proof token to ids (Booking);
  - `IPatientContactReader` gives a patient's name and phone at notification time (Notifications).
- Requires the host's rate limiter middleware (policy `otp`).

## Data: schema `patients`
| Table | Key columns and constraints |
| --- | --- |
| `patients` | `id`, `full_name` (2–100 chars), `phone_e164` (**unique**, E.164 CHECK), `created_at_utc`, `updated_at_utc` |
| `otp_challenges` | `id`, `phone_e164` (CHECK), `code_salt` (16 bytes), `code_hash` (32 bytes, SHA-256), `expires_at_utc` > `created_at_utc`, `attempt_count` ≤ `max_attempts`, `consumed_at_utc`; index `(phone_e164, created_at_utc)` |
| `verification_proofs` | `id`, `token_hash` (32 bytes, **unique**), `patient_id` → patients, `challenge_id` → otp_challenges (**unique**: one proof per challenge), `expires_at_utc` |

No raw OTP code or proof token is ever stored, logged or returned twice.

## OTP flow and security
1. **`POST /api/otp/send {phone}`**
   - The phone must be strict E.164 with Latin digits.
   - Under a **per-phone transaction advisory lock**, the service checks the resend cooldown and the hourly
     limit, then stores a challenge holding a random 6-digit code (`RandomNumberGenerator`) as
     SHA-256(salt ‖ challengeId ‖ code).
   - After commit, the code goes to the `IOtpSender` transport.
   - It returns `202 {challengeId, expiresAtUtc, resendAfterSeconds, codeLength}`. The response is the same for
     every valid phone, so it never reveals whether someone is already a patient.
2. **`POST /api/otp/verify {challengeId, code, fullName}`**
   - Takes the challenge row with `SELECT … FOR UPDATE` and counts the attempt.
   - Compares in constant time (`CryptographicOperations.FixedTimeEquals`).
   - On success, in **one transaction** it:
     - consumes the challenge;
     - upserts the patient (`INSERT … ON CONFLICT (phone_e164) DO UPDATE`, which is race-safe);
     - creates a proof. The token is 256 random bits and only its SHA-256 is stored.
   - It returns `200 {verificationToken, expiresAtUtc}`. The token is a bearer secret: the client keeps it in
     memory and sends it in a request **body**, never a URL.
3. **Booking** resolves the token through `IPatientVerification`. Single use is enforced by Booking's unique
   `appointments.verification_proof_id`.

| Status | `code` |
| --- | --- |
| 400 | `otp.invalid_phone`, `otp.invalid_request` (with `errors`), `otp.code_incorrect` (with `attemptsRemaining`) |
| 422 | `otp.challenge_unavailable` (unknown, expired, used or locked: request a new code) |
| 429 | `otp.resend_too_soon` / `otp.send_limit_reached` (with `retryAfterSeconds` + `Retry-After`), `rate_limit.exceeded` (per client IP) |
| 503 | `otp.unavailable` (policy or transport not configured: **fail closed**) |

**Logs** contain challenge and proof ids only, never codes, tokens, phones or names. A test proves this.

## Configuration: `Patients:Otp` (unapproved policy, no code defaults)
| Key | Bounds | Development placeholder (not approved) |
| --- | --- | --- |
| `CodeLifetimeMinutes` | 1–30 | 5 |
| `MaxAttempts` | 1–10 | 5 |
| `ResendCooldownSeconds` | 10–3600 | 60 |
| `MaxSendsPerPhonePerHour` | 1–20 | 5 |
| `ProofLifetimeMinutes` | 1–60 | 15 |
| `RequestsPerMinutePerClient` | 1–600 | 30 |

The endpoints answer 503 unless every value is set **and** a transport is configured. Production has neither.

## Deferred
- **Real provider:** an SMS or WhatsApp provider (owner and vendor decision).
- **Edge defences:** CAPTCHA or bot protection; per-phone-prefix or country restrictions.
- **Retention:** retention and deletion of expired challenges and proofs, and patient data retention (PRD open question).
- **Names:** name change policy. Currently the last verified name wins.
- **Proxies:** forwarded-headers configuration behind a reverse proxy, so the rate limiter sees real client IPs.
