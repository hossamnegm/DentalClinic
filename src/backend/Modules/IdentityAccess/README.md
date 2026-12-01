# Identity & Access module

**Owns:** staff accounts, admin sessions, roles and doctor links, the admin cookie/antiforgery setup, endpoint access
enforcement, the security audit trail and the access audit (see
[docs/ARCHITECTURE.md](../../../../docs/ARCHITECTURE.md#module-boundaries), **DEC-018** and **DEC-030** in
[docs/DECISIONS.md](../../../../docs/DECISIONS.md)).

**Status:** MVP-005 sign-in and sessions; EDHR-002A authorization foundation. Roles and the permission matrix:
[docs/edhr/ROLES_AND_PERMISSIONS.md](../../../../docs/edhr/ROLES_AND_PERMISSIONS.md).

## Rules
- References `DentalClinic.BuildingBlocks`, its own `IdentityAccess.Contracts` and `Clinic.Contracts` (doctor existence
  and activity) only. Never another module implementation or the API host.
- Owns schema `identity_access`; no other module reads or writes its tables.
- No registration endpoint, no seed data, no default credentials, no account or role HTTP API.
- Never log or audit passwords, session tokens, cookies, antiforgery tokens or patient data. Audit rows hold ids,
  codes and times only.

## Contracts (`DentalClinic.Modules.IdentityAccess.Contracts`)
| Type | Use |
|---|---|
| `StaffRoles`, `StaffPermissions` | fixed names |
| `StaffEndpointAccess` | the one access declaration every `/api/admin` endpoint carries |
| `StaffAccessSnapshot` | the request's current roles, permissions and doctor link |
| `IStaffAccessGuard` | revalidate access inside a caller's transaction (account row `FOR SHARE`) |
| `IAccessAudit` | audit in the caller's transaction, or committed before data is returned |

## Schema (`identity_access`, migrations `InitialIdentityAccessSchema`, `StaffPermissions`)
| Table | Purpose |
|---|---|
| `staff_accounts` | username, display name, PBKDF2 password hash, **legacy** role column (not authoritative), active flag, security stamp, lockout |
| `staff_sessions` | SHA-256 of the session token, security stamp at sign-in, idle and absolute expiry, revocation |
| `staff_role_assignments` | role history; at most one active row per (account, role) |
| `staff_doctor_links` | link history; at most one active link per account and per doctor |
| `security_audit_events` | sign-in and account events (CHECK-listed); append-only (trigger refuses UPDATE/DELETE) |
| `access_audit` | append-only (trigger refuses UPDATE/DELETE): actor, session, permission, action, resource id, outcome, route template, short code |

## HTTP API (`/api/admin`)
| Endpoint | Access | Notes |
|---|---|---|
| `GET auth/csrf` | anonymous | `{ token }` for `X-CSRF-TOKEN`; call again after login |
| `POST auth/login` | anonymous + CSRF | `{ username, password }` → `200` session response. Any failure, including an account without roles: `401 auth.invalid_credentials`. Rate limited |
| `POST auth/logout` | session + CSRF | `204` |
| `GET auth/me` | session | session response |
| `GET audit/access?limit=&cursor=&staffAccountId=&outcome=&action=` | `audit.read` | newest first, keyset cursor, `limit` 1–100 (default 50); `400 audit.invalid_query`. The query is audited. Appointment ids are withheld without `appointments.read` |

Session response: `{ username, displayName, roles, sessionExpiresAtUtc, permissions, linkedDoctorId,
calendarBlockScope }` (`all` | `own` | `none`).

Every response is `Cache-Control: no-store`. Error codes: `401 auth.unauthenticated`, `403 auth.forbidden`,
`403 auth.csrf_origin_rejected`, `403 auth.csrf_token_invalid`, `400 auth.invalid_request`, `400 auth.https_required`,
`503 audit.unavailable` (the required audit row could not be written; nothing was returned or changed).

## Owner CLI (the only way to manage accounts)
Run on a machine that can reach the database, with the same configuration as the API
(`ConnectionStrings__DentalClinic`). The command exits **without** starting the web server. Passwords are prompted
without echo; never pass them as arguments. The actor is the trusted host operator; audit rows say `host_operator`.

```bash
A="dotnet run --project src/backend/DentalClinic.Api -- admin"
$A provision       --username <u> --display-name "<name>" [--role clinic_admin|receptionist|doctor ...]
$A reset-password  --username <u>      # signs out every session
$A disable         --username <u>      # signs out every session; refused for the last active owner
$A enable          --username <u>
$A revoke-sessions --username <u>
$A show-access     --username <u>
$A bootstrap-owner --username <u> --confirm <u>                       # first owner only
$A grant-role      --username <u> --role <role> --confirm <u>         # clinic_admin | owner | receptionist | doctor
$A revoke-role     --username <u> --role <role> --confirm <u>
$A link-doctor     --username <u> --doctor <doctor id> --confirm <u>  # active doctor only
$A unlink-doctor   --username <u> --confirm <u>
```

- `provision` without `--role` creates a `clinic_admin` account, as before EDHR-002A (it prints this). `owner` is never
  provisioned directly.
- Without `--confirm <same username>`, access commands only print the effective change. A no-op changes nothing and
  keeps sessions. Every applied change ends the account's sessions.
- Once an owner exists, the last active `accounts.manage` holder cannot be disabled or lose `owner`.

**Usernames:** 3–64 characters: lower-case letters, digits, `.`, `_` and `-`.

**Passwords:** 14–128 characters, at least 6 different characters, without the username or common words.

| Exit code | Meaning |
|---|---|
| 0 | Done, preview printed, or nothing to change |
| 1 | Usage error |
| 2 | Refused (exists, not found, weak password, mismatch, last owner, conflicting link). Nothing changed |

### Owner who is also the dentist
```bash
$A bootstrap-owner --username <u> --confirm <u>
$A grant-role      --username <u> --role doctor --confirm <u>
$A link-doctor     --username <u> --doctor <doctor id> --confirm <u>
```
The account keeps `clinic_admin` (and so manages all blocks and books appointments) until it is revoked deliberately.

## Rollout runbook (`StaffPermissions`)
1. Back up the database and verify the backup restores.
2. Stop the application. Migrations never run at startup. The runtime database role must not own
   `identity_access.access_audit` or `security_audit_events`, or hold `TRUNCATE`/DDL on them (the append-only triggers
   cover `UPDATE` and `DELETE`).
3. `dotnet ef database update --project src/backend/Modules/IdentityAccess --startup-project src/backend/DentalClinic.Api --context IdentityAccessDbContext`
4. Deploy the new application. Existing accounts and live sessions behave as before (`clinic_admin`).
5. Check `admin show-access` for each account. Only then bootstrap an owner and grant other roles.

Do not run old application code after step 3 once any other role is granted: old code authorizes by the legacy column
and ignores revocations, so **every account would be a full `clinic_admin` again**. Do not provision accounts with old
code after the migration (they would have no role and could not sign in to the new code).
`dotnet ef database update InitialIdentityAccessSchema` is allowed only while the data is exactly the backfill: the
first audited staff request, access change or new account makes it refuse. After that, fix forward or restore the backup.

## Settings (`IdentityAccess:AdminAuth`, security defaults, bounded and validated at startup)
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
