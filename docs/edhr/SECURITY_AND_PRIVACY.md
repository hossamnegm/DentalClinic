# Security and privacy (proposed)

This is a design, not a security assessment or a compliance statement. **No legal or regulatory compliance is
claimed.** A qualified privacy/healthcare lawyer and a security review are go-live prerequisites.

## 1. Data classes

| Class | Examples | Handling |
|---|---|---|
| Clinical (S) | history, encounters, charts, images, plans, prescriptions, consents | `clinical.*` permission, audit, encrypted at rest, never in logs/URLs/browser storage |
| Identity | name, DOB, phone, address, relationships | `patients.*`, audit of search and change |
| Security | password hashes, sessions, keys, audit | existing rules (DEC-017/018); keys outside database and Git |
| Operational | ids, statuses, times | may appear in logs |

## 2. Threats and controls

| Threat | Controls | Residual risk |
|---|---|---|
| IDOR across patients | Opaque ids; server object checks on every id; composite same-patient keys; uniform 404; negative tests per endpoint | Logic defects; needs route-by-route tests |
| Over-privileged staff | Least-privilege matrix; no clinical rights for `clinic_admin`/`owner`/`receptionist`; default-deny route table | Owner can grant themselves `doctor` (audited, not prevented) |
| Insider browsing | Access audit on every read/search/download; owner review; per-staff rate limits | Clinic-wide doctor scope (OD-AUTH-03) |
| Shared-phone misassociation | No public rename/merge; grants; provisional records; verification and subject confirmation before clinical use | Wrong human selection; legacy mixed records |
| Recycled phone number | Revocation; grant must predate proof; anchor cleared | Window before staff learn of it: holder still needs a booking reference to see a booking |
| Enumeration | Identical public responses; no public search; no counts in timeline; record numbers never public; bounded search | Staff-side search is by design |
| Malicious upload | Content-based type allow-list, size and count limits, quarantine, fail-closed scan, no archives/SVG/HTML, re-encoded previews, attachment disposition, `nosniff`, sandboxed CSP, isolated parsing with resource limits | Scanner misses; parser vulnerabilities |
| File leakage | No public or pre-signed URLs; random keys; per-request authorization; envelope encryption; private network path to storage | Compromised application host |
| Tampering with records | Append-only/frozen database triggers; separate migration and runtime database roles; versions; hashes on objects | A database superuser can still alter data (OD-SEC-03: tamper-evident audit export) |
| CSRF / session theft | Existing `__Host-` Secure HttpOnly SameSite=Strict cookie, origin + antiforgery checks, server sessions, idle and absolute expiry | Unattended unlocked screen; no MFA today (OD-SEC-01) |
| XSS | Angular escaping; no `innerHTML` of clinical text; strict Content-Security-Policy; no third-party scripts in admin | Dependency compromise |
| Injection | Parameterized SQL only; CSV import treated as data; spreadsheet formula neutralization on any export | — |
| Denial of service | Request size limits, upload streaming limits, pagination caps, rate limits | Not designed for hostile internet load |
| Backup exposure | Encrypted backups, separate keys, restricted restore, restore drills | Depends on hosting (open) |

## 3. Logging, telemetry and browser

- Logs: ids, codes, durations only. No names, phones, DOB, record numbers, search terms, file names, clinical text,
  tokens, request or response bodies. Exception messages from database or parsers are reduced to type and SQLSTATE
  (existing practice). Automated test: seed sentinel values, exercise flows, assert they never appear in captured logs.
- URLs and page titles never contain personal data; search uses a request body.
- Browser: no `localStorage`, `sessionStorage`, IndexedDB, service-worker or HTTP caching of patient data
  (`Cache-Control: no-store` on all `/api/admin`); drafts are saved server-side; downloaded blobs are revoked.
- No analytics, session replay, error-reporting SaaS, external fonts or CDNs on admin pages. Any such tool needs an
  owner decision and a privacy update.
- Printing and downloading put copies outside the system's control; both are audited and the UI says so.

## 4. Transport, cookies and secrets

HTTPS end to end (existing `auth.https_required`), HSTS, forwarded headers only from known proxies, persistent
protected Data Protection key ring (DEC-018). Secrets and encryption keys come from the host's secret store; missing
keys fail closed. Database connections use TLS when not local.

## 5. Encryption, backup, restore

| Item | Proposal | Open |
|---|---|---|
| Database at rest | Host/disk encryption | provider |
| Clinical columns | No column-level encryption in V1 (it would break search and constraints); revisit | OD-SEC-02 |
| Objects | Envelope encryption per object, KEK outside database and store, rotation by re-wrapping | OD-ST-01 |
| Backups | Encrypted, off-site, database first then objects (objects are immutable and written before they become referenced as available) | frequency, RPO/RTO: OD-SEC-05 |
| Restore | Periodic drill to an isolated environment; verify counts, hashes, key access; never into development | owner |
| Key loss | Loses the files permanently; key escrow procedure required | OD-ST-01 |

## 6. Audit

`identity_access.access_audit` (who/what/when, ids only, append-only, fail closed for reads) and
`security_audit_events` (authentication and access administration). Alerting and review cadence: OD-SEC-06. Audit is
separate from clinical history ([DATABASE_DESIGN §6](DATABASE_DESIGN.md#6-audit-versus-clinical-history)).

## 7. Retention and deletion

No retention period is chosen. Until approved: nothing clinical, no consent, prescription, audit record or available
file is physically deleted. Cleanup applies only to abandoned/rejected uploads and expired idempotency data. A later
controlled-deletion process needs: written policy, legal hold, dual authorization, dry run, audit tombstone, handling
of backups. OTP challenges and proofs are currently never purged; a purge rule should be decided (OD-SEC-07) and must
not remove rows still referenced.

## 8. Development, testing and AI use

- **No real patient data** in GitHub, issues, PRs, AI prompts, tests, fixtures, screenshots, logs or development
  databases. Synthetic data is obviously fictional (e.g. "مريض تجريبي").
- Production data is never copied to development. Support diagnosis uses ids.
- Automated agents get no production access. No patient data is sent to any AI service.

## 9. Egyptian privacy and healthcare questions for qualified review

These are **questions**, not conclusions. Applicability and current text must be verified by counsel.

1. How does the Personal Data Protection Law (Law No. 151 of 2020) and its executive regulations apply to this clinic:
   sensitive health data, licences or permits, data protection officer, breach notification, transition periods?
2. Which consent or other basis is required for health data, and for children; what age and guardian proof apply?
3. May data, backups or keys be stored or processed outside Egypt (cross-border transfer)?
4. What are the retention periods and ownership rules for dental records, images and prescriptions under health
   legislation and professional syndicate rules?
5. What rights of access, correction, copy and erasure must patients be offered, and how do they interact with
   immutable medical records?
6. What makes an electronic record, signature or consent acceptable (including electronic-signature law); is a signed
   paper scan sufficient?
7. What must a prescription contain, may it be electronic or printed from software, and are there controlled-drug
   restrictions?
8. Are there rules on clinical photography, its secondary use and marketing?
9. What contracts are needed with hosting, backup, messaging and scanning providers?
10. Disclosure duties and procedures for authorities, insurers and referrals.
11. Does the website privacy notice (still a draft, DEC-028) need changes before any clinical data is recorded?

## 10. Go-live prerequisites (all must be evidenced)

Legal review answers; approved privacy notice; MFA decision implemented; production storage, keys and scanner
configured; restore drill passed; separate database roles; HTTPS and key ring verified; permission and leakage test
suites passing; dependency and security review of the upload path; incident response contact and procedure; account
list reviewed.
