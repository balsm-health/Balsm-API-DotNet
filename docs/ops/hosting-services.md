# Balsm API — Hosting Service Requirements

> What to request from a hosting provider, across **all delivery phases**.
> Verified against the codebase (`Dockerfile`, `appsettings*.json`, module wiring) and the platform specs (`Balsm-Core/NON_FUNCTIONAL_REQUIREMENTS.md`, `MIGRATION_INTEGRATION_GUIDE.md`, 13 bounded contexts).
>
> Legend: ✅ **Now** (P001 MVP, cloud deploy) · 🔭 **Future** (later phase — provision when the triggering feature lands).

Cloud deploy = `DeploymentMode=Cloud`: PostgreSQL, Dockerfile build (container image, HTTP port 5000). Standalone-only features (Supervisor, mDNS, self-update, admin SPA, HTTPS-on-port+1, SQLite) are **excluded** in cloud — not part of any hosting ask.

---

## 🌐 Environments — dev / staging / prod

We run **two** isolated cloud environments — **staging** and **prod**. Each is a **fully separate stack** — its own container ("machine"), Postgres, Redis, object-storage bucket, and secret set. **No sharing of data stores across envs** (a staging bug must never reach prod data). Local dev runs on the developer's machine (SQLite/Standalone), not on the host. The **Now** table (rows 1–9) is the **per-environment template** — stand it up once per env.

| Env | Domain | Container (vCPU / RAM) | Postgres | Scale-to-zero | Data | Compliance gate |
|-----|--------|------------------------|----------|---------------|------|-----------------|
| **staging** | `api-stg.balsm.health` | 1 vCPU / 2 GB | free tier, mirrors prod schema | **no** (E2E/UAT reliability) | **synthetic only** | region pin + DPA; no BAA (no PHI) |
| **prod** | `api.balsm.health` | 1 vCPU (burst 2) / 2 GB → 2 vCPU / 4 GB | **paid/compliant** tier — PITR + ≤6h encrypted off-site backups | **no** (cold start breaks login) | **real** | **full gate** (see Decision gate below) |

**Shared across both envs (single instance, not per-env):**
- **DNS / CDN / TLS** — one Cloudflare zone, one CNAME + auto-cert per env (row 3 already lists the three domains).
- **Sentry** — one project, separate by `environment` tag (already provisioned).
- **Resend** — free tier = 1 verified domain. Route staging OTP to a test inbox or a second subdomain (e.g. `mail-staging.balsm.health`) so non-prod mail doesn't burn prod reputation.

**Sizing rationale:** both envs stay always-on (no scale-to-zero — cold start breaks login). Only **prod** needs the paid/compliant Postgres tier — staging carries **synthetic data only**, so the hard compliance gate (region, PITR, BAA) binds prod alone. Staging can sit on the free DB tier. Region pin on prod is the irreversible call (see Data residency).

> **Assumption:** staging holds **synthetic data only** — no real patient records. If staging ever mirrors prod data, it inherits prod's full compliance gate (region, encrypted PITR backups, DPA) and the free-tier DB stops being acceptable.

---

## ✅ Now — required for MVP boot (per environment)

| # | Service | Detail | Why | Hint (free-tier pick / gotcha) |
|---|---------|--------|-----|--------------------------------|
| 1 | **Container runtime** (Linux x64) | Builds from `Dockerfile` (`mcr.microsoft.com/dotnet/aspnet:10.0`), exposes HTTP **:5000**, always-on, restart-on-failure. **~1 vCPU** (burst to 2) + **2 GB RAM**. Outbound egress. | API host. No serverless (cold starts). | Fly.io / Render / Koyeb free web service. **Disable scale-to-zero** (set min 1 instance) or OTP/latency suffers. 1 vCPU is the launch floor — .NET server GC parallelizes on 2nd core; bump to 2 vCPU / 4 GB when sustained CPU >70% or working set >1.5 GB. |
| 2 | **PostgreSQL** (managed) | Persistent + automated backups (PITR ideal), TLS. | Cloud DB (`DeploymentMode=Cloud` → Npgsql). Non-PHI only; `date_of_birth` AES-256-GCM at app layer. | Neon / Supabase free. Pick region at create — **can't move later**. Free tiers often daily-backup only → verify PITR before go-live. |
| 3 | **TLS termination + DNS** | Auto cert. Domains: `api.balsm.health`, `api-dev.*`, `api-stg.*`. | HTTPS redirect on in cloud mode. | Cloudflare DNS (free) + provider auto-TLS (Let's Encrypt). Add one CNAME per env. |
| 4 | **Transactional email** | **Resend** — email OTP. API key + verified sending domain (SPF/DKIM/DMARC on the DNS above). | Auth (OTP login). | Resend free = 3k emails/mo, 1 domain. Verify DKIM day 1 or OTP lands in spam. |
| 5 | **Secret/env store** (encrypted at rest) | DB conn string, JWT HS256 signing key, AES-256-GCM key (`date_of_birth`, FR-048), Resend key, Google/Apple OIDC client id+secret, reCAPTCHA Enterprise key, `Sentry__DSN`. | Config injection. | Use the provider's secret manager — never `.env` in repo. JWT + AES keys ≥32 bytes; plan rotation. |
| 6 | **Error + ops logging** | **Sentry** (PHI-scrubbed) — **already provisioned** (existing premium SaaS subscription). Host only needs `Sentry__DSN` env var (see row 5). No compute/storage from provider. | Crash/error visibility + app/ops log capture (Sentry Logs). | Zero new cost — reuse existing sub, set `Sentry__DSN`, dual-write Serilog → Sentry. **Audit logs (7yr) go to cold storage, not Sentry** — see healthcare table. |
| 7 | **Redis** (managed) | Provision **upfront** so the free tier reserves capacity. Code wires it when API runs 2+ replicas / adds L2 cache. | Shared rate-limit + cache + SignalR backplane. Today `OtpRateLimitPolicies.cs:8` uses single-host `IMemoryCache`. | Upstash Redis free (10k cmd/day), serverless pay-per-use. Skip wiring until 2nd replica exists. |
| 8 | **Object storage (S3-class)** | Provision **upfront** (bucket + keys). Wired when first server-side upload / backup-offload lands. | Durable blobs: uploads, backup/log offload. Today backups → local `/data` volume. | Cloudflare R2 free 10GB, **zero egress fee** — pairs with row-9 CDN. S3-compatible API. |
| 9 | **CDN** | Edge cache in front of website + static assets + API read responses / image & QR delivery. | Geo latency, offload, caching headers (NFR §11.2). | Cloudflare free CDN over everything. Set `Cache-Control` per endpoint; **never cache** PHI/auth responses. |

> Rows 7–9 are **requested now, wired in code later**. Not yet referenced in the codebase — ask the provider upfront so the free tier reserves them; flip on as each feature phase lands.

**External integrations (egress + secrets only — host does not provide):** Google OIDC, Apple OIDC, reCAPTCHA Enterprise, **push — FCM (Android) + APNs (iOS)** (host needs outbound egress + secret store only; NFR ≥ 5,000 push/min is app-side throughput), **payment — Stripe / Paymob / Fawry** (egress + secret + inbound webhook URL only; Billing & Finance context), iCloud Drive + Google Drive (client-side user PHI backup blobs — no server storage).

**Minimal free-tier ask (per environment):** 1 always-on container (**1 vCPU**, 2 GB RAM) + 1 Postgres (persistent+backup) + 1 Redis + 1 object-storage bucket + outbound egress + secret store. Shared once across both envs: CDN + TLS custom domains, Resend, Sentry (Sentry already provisioned). Stand this up **×2** (staging / prod) — prod on a paid/compliant Postgres tier, staging on free.

---

## 🔭 Future — provision when the phase lands

Each row names the **trigger** (the feature/bounded context that forces it) so nothing is bought early.

> Redis, object storage, and CDN are in the **Now** table (rows 7–9) — requested upfront even though wired later.

| # | Service | Trigger (phase / context) | Why | Hint (free-tier pick / gotcha) |
|---|---------|---------------------------|-----|--------------------------------|
| F1 | **Realtime (WebSocket / SignalR)** | Real-time chat / messaging + live updates (Messaging, Sessions). | Push live data to clients without polling. | **First future need** — SignalR self-hosts on the container; backplane = row-7 Redis only when multi-node. No new paid service. |
| F2 | **Large object storage + DICOM server / PACS** | **Radiology** context (ImagingOrder, Study, PACS); DICOM migration. | Imaging archives are large, long-retention. Sized separately from the row-8 bucket. | Orthanc (open-source DICOM) over R2/S3 backend. Volume kills free tiers — budget paid storage. |
| F3 | **Message queue** (RabbitMQ / SQS / Kafka-class) | Async email/Resend send with retry; cross-context domain events; in-app messaging fan-out. NFR: "persist undelivered, retry exponential backoff". | Decouple bounded contexts; durable delivery + dedup; OTP request returns fast, survives Resend outage. | Today OTP send is a direct inline call (`OtpService.cs:51`). Start with a **Postgres outbox** — no new infra; CloudAMQP free (1M msg/mo) when volume demands. |
| F4 | **Search index** (OpenSearch / Elasticsearch) | Clinical Records search; avoid `LIKE '%term%'` on large tables (NFR §11.1). | Full-text + faceted search over records. | Use **Postgres FTS / `pg_trgm`** first — free, already have the DB. Dedicated index only when it outgrows. |
| F5 | **HL7 / FHIR interface engine** | External healthcare system integration (`MIGRATION_INTEGRATION_GUIDE.md`); `/metadata` CapabilityStatement (R4). | Anti-corruption boundary; HL7 v2/v3 ↔ FHIR ↔ domain. Egress to insurance/pharmacy networks. | Firely SDK or HAPI FHIR facade. Heavy — its own service, not a free-tier fit. |

---

## ⚕️ Healthcare / regulatory constraints on the host

Compliance targets: **Egypt PDPL** (primary), GDPR, HIPAA-design, DPG. Source: `Balsm-Core/CERTIFICATIONS.md`, `NON_FUNCTIONAL_REQUIREMENTS.md`. These constrain **which** provider/tier is acceptable — not just what to switch on.

**Design that lowers the bar:** PHI lives **on-device** (SQLite/SQLCipher). Cloud holds **non-PHI only**; the single cloud PHI field `date_of_birth` is **AES-256-GCM encrypted at the app layer** (FR-048), audited on every write. So the provider never sees plaintext PHI — this is what makes a free tier even thinkable.

| Requirement | What the host must offer | Notes | Hint (how to satisfy cheaply) |
|-------------|--------------------------|-------|-------------------------------|
| **Data residency** | Region pinning; keep data in the entity's region. | PDPL bars cross-border PHI transfer without consent + legal basis. Egypt/GCC region ideal. Verify free tier's region before committing. | Pick EU/ME region at project create on Neon/Supabase — irreversible. No ME region? Frankfurt is the usual fallback. |
| **Encryption at rest** | AES-256 on disk + DB volume. | NFR: "all data at rest must be encrypted using AES-256." App-layer AES-256-GCM on `date_of_birth` is on top of this. | Managed Postgres + R2 = AES-256 by default; just cite their docs in the compliance file. |
| **Encryption in transit** | TLS everywhere (row 3) incl. DB connection. | | Force `Ssl Mode=Require` (Npgsql) in the conn string — don't trust the default. |
| **Backups** | Automated **≤ every 6h**, PITR, **encrypted**, stored **geographically separate** from primary. Quarterly restore test. | Most free Postgres tiers do daily-only / no PITR — check, may force a paid DB. | **Likeliest paid line item.** If free DB lacks PITR, add a 6h `pg_dump` → R2 cron as a stopgap. |
| **Audit-log retention** | Durable storage: **7 years** audit logs, **90 days** operational logs. | Drives log-sink + object-storage (row 8) sizing. | Hot DB for 90d, then ship audit rows to cold R2/Glacier-class. Don't keep 7yr in Postgres. |
| **BAA / DPA** | A signed Data Processing Agreement (PDPL/GDPR). HIPAA **BAA** only if any PHI reaches cloud. | Free tiers usually **won't sign a BAA** → acceptable *only because* cloud carries no plaintext PHI. If that ever changes, the free tier is disqualified. | Click-through **DPA** is common on free tiers (GDPR); grab it. BAA is paid-only — fine while no plaintext PHI. |
| **Sub-processor disclosure** | Provider is itself a sub-processor; must be listed in the data-safety filing. | Alongside Resend, iCloud/Google Drive, reCAPTCHA, Sentry. | Keep a `SUBPROCESSORS.md`; add a row on every new vendor — gate it in PR review. |
| **Right to erasure** | Ability to hard-purge on request within 30 days (or anonymize where retention is legally required). | PDPL + GDPR. Backups must age out too. | Build the purge job early; set backup retention **< 30d** so erased data ages out without manual scrub. |
| **Tenancy isolation** | No cross-tenant data bleed (cache keys, backups, logs include tenant id). | NFR caching rules. | Prefix every cache key + storage path with `tenantId` from day 1 — retrofitting is painful. |

> **Decision gate before accepting the free hosting:** (1) does it sign a DPA, (2) can it pin region, (3) AES-256 at rest, (4) ≤6h encrypted off-site backups + PITR. If any is "no", that workload (esp. Postgres) may need a paid/compliant tier even if compute stays free.

### HIPAA — conditional, not required for MVP

HIPAA is **US** law. NFR mandate is *"designed for HIPAA with BAA support"* — **design-for**, not certify-now. Primary market is the Arab world / **Egypt (PDPL)**, so HIPAA does **not** attach to the MVP.

**Why MVP is clear:** cloud holds **no plaintext PHI** — PHI is on-device, and the one cloud PHI field (`date_of_birth`) is AES-256-GCM encrypted at the app layer. The provider sees ciphertext only, so HIPAA's infrastructure obligations don't bind the host today. **A free tier is acceptable for the MVP.**

**HIPAA triggers when** either: (a) a **US covered-entity** customer is onboarded, or (b) **plaintext PHI** ever lands in the cloud. At that point the host must satisfy:

| HIPAA Security Rule | Infrastructure requirement | MVP status | Hint (what to do if it triggers) |
|---------------------|----------------------------|------------|----------------------------------|
| §164.314 — BAA | **Signed BAA** with the host **and every** PHI-touching sub-processor (Resend, etc.) | ❌ free tiers won't sign — **hard blocker** | AWS/Azure/GCP sign BAA free, but only over their HIPAA-eligible services. Migrate the PHI workload there, not the whole stack. |
| Physical safeguards | Host on its **HIPAA-eligible service** list + **SOC 2 Type II / ISO 27001 / HITRUST** attestation | ❌ verify provider | Request the provider's SOC 2 report (usually under NDA) before signing anything. |
| §164.312 — audit controls | ePHI-access audit logs, **≥ 6yr** retention | ✅ doc already requires 7yr | Reuse the healthcare-table audit pipeline; HIPAA's 6yr ≤ our 7yr. |
| §164.312 — encryption | AES-256 at rest + TLS in transit | ✅ already (rows 2–3 + healthcare table) | No change needed — already meets the addressable spec. |
| §164.308 — contingency | Backup + tested **disaster-recovery** plan | ✅ ≤6h / PITR / quarterly restore | Write the DR runbook now; HIPAA wants it documented + tested, not just configured. |
| Access control / auth | RBAC, unique user IDs, auto-logoff | ✅ app (permissions + JWT) | App-layer, not a host ask — no provider action. |
| Integrity | soft-delete + immutable audit + optimistic concurrency | ✅ app rules | App-layer, not a host ask — no provider action. |

> **Action if HIPAA triggers:** move PHI-touching workloads (Postgres, any plaintext-PHI store) to a **HIPAA-eligible paid tier** (AWS / Azure / GCP HIPAA programs) under a signed BAA. Ciphertext-only compute can stay on the cheaper tier. Do **not** accept a free host that cannot sign a BAA once any plaintext PHI is in scope.

---

## Provisioning cheat-sheet

- **Environments:** stand up rows 1–9 **×2** (staging / prod) — isolated stacks; CDN/TLS/Resend/Sentry shared once. Only prod needs the paid/compliant Postgres tier; staging free (synthetic data only). Local dev runs on the developer's machine, not the host.
- **Phase 1 (now):** rows 1–9. Rows 1–6 boot the MVP; rows 7–9 (Redis, object storage, CDN) requested upfront, wired as features land.
- **Engagement:** F1 (realtime), F3 (queue).
- **Clinical depth:** F2 (radiology/PACS), F4 (search), F5 (FHIR/HL7).

## Immediate account deletion (dev/staging only)

`POST /deletion/immediate` erases the caller's account at once instead of after the grace period, so testers can re-run sign-up flows. It is gated by `Deletion:AllowImmediate` (default `false`; the endpoint answers 404 when off).

- **Local dev:** on in `appsettings.Development.json`.
- **Staging:** set the variable (not secret) `DELETION_ALLOW_IMMEDIATE=true` on the `staging` GitHub environment. The staging deploy passes it over SSH; `deploy-staging.sh` upserts it into the compose env file and `docker-compose.yml` maps it to `Deletion__AllowImmediate` (default `false`).
- **Production:** never. `deploy-production.yml` does not carry the variable, so production always answers 404.

## Deploy settings: GitHub environments

Both deploy workflows read every setting by its plain name (`SOCIAL_SIGN_IN_ENABLED`, `DELETION_GRACE_PERIOD`, `SENTRY_DSN`, …); there are no `PROD_`-prefixed keys. Where a value lives decides which deploy gets it:

- **`production` environment** (Settings → Environments): values only production has. `deploy-production.yml` runs in it.
- **`staging` environment**: values only staging has (`SOCIAL_SIGN_IN_ENABLED`, `DELETION_ALLOW_IMMEDIATE`, sample rates). `deploy-staging.yml` runs in it.
- **Repository level**: values both share: `HOST` / `USERNAME` / `PASSWORD` (one server, two checkouts), `GOOGLE_CLIENT_ID`, `APPLE_CLIENT_ID`, `APPLE_TEAM_ID`, `APPLE_KEY_ID`, `APPLE_PRIVATE_KEY`, `RESEND_API_KEY`, `SENTRY_DSN`.

An environment value wins over a repository one of the same name. The reverse is the trap: a key unset on an environment falls back to the repository value, so an environment-specific value left at repository level reaches the other environment. Keep every such value on its environment, and set `SOCIAL_SIGN_IN_ENABLED` on both explicitly.

## Account-deletion grace period and purge schedule

`Deletion:GracePeriod` (TimeSpan, e.g. `7.00:00:00`, `00:05:00`) is how long a confirmed deletion can be cancelled; `Deletion:PurgeCron` (UTC, 5-field cron) is when the purge job erases accounts whose grace period has ended. Unset they are 7 days and nightly at 04:00 UTC. The confirmation email (en/ar) and the confirm pages state the configured period; `grace_until` in the API responses is computed from it.

- **Production:** 7 days / nightly. `deploy-production.yml` sends `DELETION_GRACE_PERIOD` / `DELETION_PURGE_CRON` from the `production` environment's variables of the same names, defaulting to `7.00:00:00` / `0 4 * * *`.
- **Staging:** 5 minutes / every minute. `deploy-staging.yml` defaults to `00:05:00` / `* * * * *` (override with the `staging` environment's variables `DELETION_GRACE_PERIOD` / `DELETION_PURGE_CRON`); `deploy-staging.sh` upserts them and `docker-compose.yml` maps them to `Deletion__GracePeriod` / `Deletion__PurgeCron`.
- **Local dev:** 5 minutes / every minute in `appsettings.Development.json` (the "Run API (Cloud)" launch profile runs as Development).
- **Boot check:** the API refuses to start with a grace period of zero or less, an invalid cron, or — on any host whose `ASPNETCORE_ENVIRONMENT` is not `Staging` or `Development` (unset or a test host counts as production) — a grace period under 7 days. So a staging value can never shorten production.
- **Overlap:** the purge runs one at a time per instance (each run finishes before the next occurrence is computed). A failed Apple revoke is retried on every run until 5 days past the grace period, so on staging that is once a minute.

## Account-deletion email confirmation (production)

With `Deletion:ConfirmByEmail` on, `POST /deletion/intake` no longer starts the grace period. It emails a single-use link (24 h; only its SHA-256 hash is stored, one active per account) to the account's email, through the same Resend setup and `Otp:LinkBaseUrl` as the sign-in link. The intake response says `confirmation: "email"` and `grace_until: null`. The link opens `GET /deletion/confirm?token=…` (`t` is still accepted), a page whose button POSTs the token (a GET changes nothing, so mail scanners cannot confirm it). The POST is anonymous, rate-limited per IP (10/min), starts the normal grace period, and answers 410 for an expired, used or unknown link. An account with no stored email falls back to the in-app confirmation (logged with the user id only).

- **Production:** on. `deploy-production.yml` sends `DELETION_CONFIRM_BY_EMAIL` from the `production` environment's variable `DELETION_CONFIRM_BY_EMAIL`, defaulting to `true`.
- **Staging / local dev:** off (`docker-compose.yml` and `bootstrap-staging-env.sh` default to `false`). Set the staging variable `DELETION_CONFIRM_BY_EMAIL=true` to try it there.
- **Boot check:** with `Deletion:ConfirmByEmail` on, the API refuses to start unless `Resend:ApiKey` is set (`RESEND_API_KEY`: the `production` GitHub environment's if set there, else the repository's). Without it no link would ever arrive.

The email is in English or Arabic (right-to-left), from the intake request's `Accept-Language`; the language is stored on the request so a resend matches. It also carries a "Didn't request this?" section: ignoring it is safe (the link expires in 24 h), a cancel link (`GET /deletion/cancel?token=…`, whose button POSTs the token and drops the request), and advice to change the password.

The app reads `GET /account/deletion/status` (`none` | `awaiting_email_confirmation` with a masked address | `scheduled`), can `POST /account/deletion/resend` (new token, old link 410, 3 per hour per user) and `POST /account/deletion/cancel-pending`. `POST /deletion/confirm` answers JSON when the request sends or accepts `application/json`, for the app's universal-link handler.

Every step is written to `deletion_audit` (user id, event, time: `requested`, `resent`, `cancelled`, `confirmed`, `expired`), never an address.

### Re-authentication

`POST /deletion/intake` and `POST /deletion/immediate` (all environments) require proof of a recent sign-in in `reauth`: `password` for an email identity with a password, `apple` (ID token + raw nonce) or `google` (ID token), whose `sub` must be one of the account's own identities, or `email_code`: a single-use six-digit code (10 minutes) from `POST /account/deletion/reauth-code`, emailed to the email identity's address or else the Apple/Google sign-in email (Apple private relay included), at most 3 per 15 minutes per user. Only device-only accounts are exempt; code-only email accounts use `email_code`. 403 `ReauthRequired` lists the account's `methods`; `ReauthFailed` otherwise; after 5 failures (wrong codes included) in 15 minutes per user, 429. Codes are stored as HMAC hashes (`Otp:HmacSecret`) in the Auth module's `reauth_challenge` table, sent through Resend like every other code, and never logged; without `Resend:ApiKey` the code is not sent (use `Otp:DevCode` with an allowlisted address on staging/dev). Apple and Google re-auth use the same `Apple:ClientId` / `Google:ClientId` as sign-in; nothing new to configure.

### Universal / app links

This API host does not serve `/.well-known/apple-app-site-association` or `/.well-known/assetlinks.json`, so the emailed `https://<api host>/deletion/confirm|cancel?token=…` links open the web pages. For the app to open them, those files must be served from the API host with the `/deletion/*` paths.
