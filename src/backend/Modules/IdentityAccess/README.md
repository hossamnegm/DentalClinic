# Identity & Access module

**Owns:** staff accounts, admin sessions, the admin cookie/antiforgery setup and the security audit trail
(see [docs/ARCHITECTURE.md](../../../../docs/ARCHITECTURE.md#module-boundaries) and **DEC-018** in
[docs/DECISIONS.md](../../../../docs/DECISIONS.md)).

**Status:** MVP-005: admin sign-in, sessions, CSRF protection and owner-only account provisioning. There is a single
**provisional** role `clinic_admin`; the real staff role model is an owner decision that is still pending.

## Rules
- References `DentalClinic.BuildingBlocks` only. Never reference another module project or the API host.
- Owns schema `identity_access`; no other module reads or writes its tables.
- No registration endpoint, no seed data, no default credentials, no role-assignment API.
- Never log or audit passwords, session tokens, cookies, antiforgery tokens or patient data. Audit rows hold only an
  event type, the account id, the session id and a timestamp.

## Schema (`identity_access`, migration `InitialIdentityAccessSchema`)
| Table | Purpose |
|---|---|
| `staff_accounts` | username (unique, normalized lower-case), display name, PBKDF2 password hash, role, active flag, security stamp, failed-login counter, lockout end |
| `staff_sessions` | SHA-256 of the 256-bit session token (unique), security stamp at sign-in, idle and absolute expiry, revocation |
| `security_audit_events` | event type (CHECK-listed), account id, session id, time |

## HTTP API (mapped by the host on `/api/admin`, which requires the `clinic_admin` policy by default)
| Endpoint | Auth | Notes |
|---|---|---|
| `GET /api/admin/auth/csrf` | anonymous | `{ token }` for the `X-CSRF-TOKEN` header; sets the HttpOnly `__Host-DentalClinic.Csrf` cookie. Call again after login. |
| `POST /api/admin/auth/login` | anonymous + CSRF | `{ username, password }` → `200 { username, displayName, roles, sessionExpiresAtUtc }` and the session cookie. Any failure: `401 auth.invalid_credentials`. Rate limited (`429 rate_limit.exceeded`). |
| `POST /api/admin/auth/logout` | admin + CSRF | Revokes the server session, clears the cookie, `204`. |
| `GET /api/admin/auth/me` | admin | Current account. |

Every `/api/admin` response is `Cache-Control: no-store`. Error codes:
- `401 auth.unauthenticated`
- `403 auth.forbidden`
- `403 auth.csrf_origin_rejected`
- `403 auth.csrf_token_invalid`
- `400 auth.invalid_request`
- `400 auth.https_required`

## Owner CLI (the only way to manage accounts)
Run on a machine that can reach the database, with the same configuration as the API
(`ConnectionStrings__DentalClinic`). The command exits **without** starting the web server. Passwords are prompted
without echo; never pass them as arguments. When stdin is redirected (automation), one line is read per prompt.

```bash
dotnet run --project src/backend/DentalClinic.Api -- admin provision       --username <name> --display-name "<name>"
dotnet run --project src/backend/DentalClinic.Api -- admin reset-password  --username <name>   # signs out every session
dotnet run --project src/backend/DentalClinic.Api -- admin disable         --username <name>   # signs out every session
dotnet run --project src/backend/DentalClinic.Api -- admin enable          --username <name>
dotnet run --project src/backend/DentalClinic.Api -- admin revoke-sessions --username <name>
```

**Usernames:** 3–64 characters: lower-case letters, digits, `.`, `_` and `-`.

**Passwords:** 14–128 characters, at least 6 different characters. They must not contain the username or common words.

**Exit codes:**
| Code | Meaning |
|---|---|
| 0 | Done |
| 1 | Usage error |
| 2 | Refused: already exists, not found, weak password or mismatch |

## Settings (`IdentityAccess:AdminAuth`, security defaults, all bounded and validated at startup)
| Setting | Default | Bounds |
|---|---|---|
| `IdleTimeoutMinutes` | 30 | 5–240 |
| `AbsoluteLifetimeHours` | 8 | 1–24 |
| `MaxFailedAttempts` | 5 | 3–20 |
| `LockoutMinutes` | 15 | 1–1440 |
| `LoginRequestsPerMinutePerClient` | 10 | 1–120 |
| `PasswordHashIterations` | 210000 | 210000–2000000 |

## Production prerequisites (deployment choices are not made here)
1. **HTTPS as seen by the app.** The cookies are `Secure`/`__Host-`. Plain-HTTP admin requests are refused with
   `400 auth.https_required`. Outside Development the host also enables HSTS and HTTPS redirection.
2. **Reverse proxy.** If TLS terminates at a proxy, configure `ForwardedHeadersOptions` with the proxy's
   `KnownProxies`/`KnownNetworks` and call `UseForwardedHeaders()` first. Then the scheme is `https`, the `Origin`
   check compares the public host, and the login rate limiter sees real client IPs. Without this, every client
   shares the proxy's rate-limit partition.
3. **Data Protection key ring.** Session and antiforgery cookies are encrypted with ASP.NET Core Data Protection.
   Persist and protect the key ring (shared by all instances). Otherwise every restart or new instance signs
   everyone out (fail-closed, but disruptive).
4. **Same origin.** Serve the Angular app and `/api` from one origin (DEC-010). There is no CORS, by design.

## Local development
Admin sign-in needs HTTPS locally too:

```bash
dotnet run --project src/backend/DentalClinic.Api --launch-profile https   # https://localhost:5081
cd src/web && npm run start:https                                          # https://localhost:4200, proxies /api
```

Trust the .NET dev certificate once with `dotnet dev-certs https --trust`. Your browser will warn once about
`ng serve --ssl`'s self-signed certificate. Then provision a local, fictional account with `admin provision`.
