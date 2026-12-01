# Patients module

**Owns:** patient contact and verified identity (see [docs/ARCHITECTURE.md](../../../../docs/ARCHITECTURE.md#module-boundaries)).

**Status:** OTP verification and proofs (MVP-004, MVP-009) and, from EDHR-002B (Issue #41, DEC-031), stable patient
records, channel grants and narrow staff administration. There is no patient directory, name search, profile editing,
merge, verification or clinical data.

## Rules
- References `DentalClinic.BuildingBlocks` and the `Patients`, `Notifications`, `IdentityAccess` and `Booking`
  **contracts** only. No other module's implementation.
- Other modules use `Patients.Contracts` only:
  - `IPatientVerification` / `IPatientManagementVerification` resolve proof tokens (Booking);
  - `IPatientChannelAuthority`: may this proof book or manage under this record (share-locked in the caller's
    transaction);
  - `IPatientRecordGuard`: a usable record for a visit subject;
  - `IStaffPatientRegistry`: the record of a staff booking, in the booking transaction;
  - `IPatientContactReader`: name, record number and CURRENT contact phone (may be null).
- Requires the host's rate limiter middleware (policy `otp`).

## Identity (EDHR-002B)
- Design and matching rules: [IDENTITY_AND_MIGRATION](../../../../docs/edhr/IDENTITY_AND_MIGRATION.md); migration,
  rollback and the `patients …` owner commands: [ROLLBACK_RUNBOOK](../../../../docs/edhr/ROLLBACK_RUNBOOK.md).
- `Identity/` public resolution, per-phone lock, grant authority; `Admin/` staff endpoints under `/api/admin/patients`;
  `Operations/` dry run, review cases, activation (closed) and rollback check.
- `Patients:Identity:ProvisionalAlertThreshold` (1–100, default 5, owner-approved soft alert).
- Phone sharing activation cannot be configured on.

## Data: schema `patients`
| Table | Key columns and constraints |
| --- | --- |
| `patients` | `id`, `full_name` (2–100 chars), `phone_e164` (**unique**, E.164 CHECK), `created_at_utc`, `updated_at_utc` |
| `otp_challenges` | `id`, `phone_e164` (CHECK), `key_id` (which server key; CHECK), `code_salt` (16 bytes), `code_mac` (32 bytes, **HMAC-SHA256 with a server-side key**), `expires_at_utc` > `created_at_utc`, `attempt_count` ≤ `max_attempts`, `consumed_at_utc`; index `(phone_e164, created_at_utc)` |
| `verification_proofs` | `id`, `token_hash` (32 bytes, **unique**), `patient_id` → patients, `challenge_id` → otp_challenges (**unique**: one proof per challenge), `expires_at_utc` |
| `management_proofs` (MVP-009) | `id`, `token_hash` (32 bytes, **unique**), `patient_id` → patients (**nullable**: phone without patient), `challenge_id` (**unique**), `reference_hash` (SHA-256 of the normalized booking reference), `expires_at_utc` |

No raw OTP code or proof token is ever stored, logged or returned twice.

## OTP flow and security
1. **`POST /api/otp/send {phone}`**
   - The phone must be strict E.164 with Latin digits.
   - Under a **per-phone transaction advisory lock**, the service checks the resend cooldown and the hourly
     limit. It then stores a challenge holding a random 6-digit code (`RandomNumberGenerator`) as
     **HMAC-SHA256(server key, domain ‖ salt ‖ challengeId ‖ code)**, together with the key id. The key is not in
     the database, so a database copy alone cannot be used to test even one guess (tested).
   - After commit, the code goes to the `IOtpSender` transport.
   - It returns `202 {challengeId, expiresAtUtc, resendAfterSeconds, codeLength}`. The response is the same for
     every valid phone, so it never reveals whether someone is already a patient.
2. **`POST /api/otp/verify {challengeId, code, fullName}`**
   - Takes the challenge row with `SELECT … FOR UPDATE` and counts the attempt.
   - Compares in constant time (`CryptographicOperations.FixedTimeEquals`).
   - On success, in **one transaction** it:
     - consumes the challenge;
     - takes the per-phone lock and chooses or creates the record (`PublicIdentityResolver`; never renamed);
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
- **Verification and profile:** formal identity verification, demographics and merge are EDHR-002C.
- **Proxies:** forwarded-headers configuration behind a reverse proxy, so the rate limiter sees real client IPs.

## OTP server key (`Patients:OtpSecrets`): required, never committed
A 6-digit code has only 10^6 values. A plain or salted hash stored next to its salt can therefore be brute-forced
offline in about a second. Codes are instead stored as an HMAC keyed by a **server-side secret that lives outside
PostgreSQL and outside Git**.

| Setting | Meaning |
| --- | --- |
| `Patients:OtpSecrets:CurrentKeyId` | Key id used for new challenges: 1–32 characters from `A-Z a-z 0-9 _ -`. |
| `Patients:OtpSecrets:Keys:<id>` | Base64 of **at least 32 random bytes**. One entry per key id. |

**There is no default key in any environment.** A missing current key, a short or non-base64 key, or an
unknown current id means OTP and booking answer 503 (fail closed). Validation messages name the setting, never
the value.

**Local development** stores a key in user-secrets (outside the repository):

Bash:

```bash
dotnet user-secrets --project src/backend/DentalClinic.Api set "Patients:OtpSecrets:Keys:dev1" "$(openssl rand -base64 32)"
dotnet user-secrets --project src/backend/DentalClinic.Api set "Patients:OtpSecrets:CurrentKeyId" "dev1"
```

PowerShell:

```powershell
$bytes = New-Object byte[] 32; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
dotnet user-secrets --project src/backend/DentalClinic.Api set "Patients:OtpSecrets:Keys:dev1" ([Convert]::ToBase64String($bytes))
dotnet user-secrets --project src/backend/DentalClinic.Api set "Patients:OtpSecrets:CurrentKeyId" "dev1"
```

**Other environments** take the key from a secret store or environment variables, for example
`Patients__OtpSecrets__CurrentKeyId=k2026a` and `Patients__OtpSecrets__Keys__k2026a=<base64>`. The key never goes
in appsettings files, logs, the database or the repository.

**Rotation (no downtime):**
1. Add the new key `Keys:<new>` and set `CurrentKeyId=<new>`. New challenges use it.
2. Keep the old key for at least `Patients:Otp:CodeLifetimeMinutes`, because each challenge remembers its key id.
3. Remove the old key. Any challenge still using it becomes unusable, and the patient simply requests a new code.

If a key may have leaked, remove it immediately. Its outstanding codes stop working, which is safe.

**Legacy rows:** migration `KeyedOtpVerifier` renames `code_hash` to `code_mac`, tags pre-existing rows
`key_id = 'legacy-sha256'` (never configured) and expires any that are still pending. No unkeyed code can be
verified again (tested).

Proof tokens are 256 random bits, so they stay unkeyed SHA-256: offline guessing is infeasible.

## Booking management verification (MVP-009, DEC-022)
`POST /api/otp/verify-management` `{challengeId, code, bookingReference}` uses the same challenge checks as
`/api/otp/verify` but never writes `patients.patients`: it issues a management proof bound to the verified phone and to
the reference hash, naming no patient (`authority = 'grants'`). Same response whatever exists. Booking resolves it
through `IPatientManagementVerification` and asks `IPatientChannelAuthority` per booking record; booking-creation proofs
are not management proofs and vice versa. Proofs of earlier builds (`legacy`) stay limited to the patient they recorded.

## Staff patient registration (MVP-010, DEC-023; EDHR-002B)
`IStaffPatientRegistry.RegisterAsync(request, transaction)` runs inside the caller's PostgreSQL transaction under the
per-phone lock. Without a selection: no holder creates the record, contact and grant; one holder is reused (never
renamed, no grant added); several are refused. A selected or explicitly new record gets a grant only with the explicit
option and a reason. `registered_via` records the origin.
