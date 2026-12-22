---
context: Identity & Access
plane: cross-plane
features:
  - "P001: account deletion FSM (request → re-auth → grace period (Deletion:GracePeriod, default 7 days) → purge | cancel-via-login)"
  - "P001: Sign in with Apple token revoke on confirm (Apple 5.1.1(v))"
  - "P001: final purge (auth.users, profiles, emergency tokens, avatar; username released)"
  - "P001: deletion_log retention record (hashed user_id + reason, 2-year, disclosed pre-confirm)"
  - "P001: web deletion entry balsm.health/account/delete (Google Play requirement)"
---

# Balsm.Deletion

Account-deletion lifecycle module: the compliance-driven deletion state machine (Apple 5.1.1(v), Google Play User Data, Egypt PDPL 151/2020; purge SLA ≤30 days). Maps to the **Identity & Access** bounded context — canvas: `Balsm-Core/architecture/bounded-contexts/identity-access.md`.

Publishes `AccountDeletionConfirmed` (triggers immediate on-device PHI wipe in Personal Health) and `AccountPurged`.

Layers: `Api` → `Application` → `Domain` → `Infrastructure` (+ SQLite migrations).

## Request lifecycle (API)

- `POST /account/deletion/reauth-code` — emails a single-use code for `reauth` method `email_code` (to the email identity, else the Apple/Google sign-in email); 404 `NoEmailOnFile`, 429 after 3 per 15 minutes.
- `POST /deletion/intake` — re-authentication (`reauth`) (`password` | `apple` | `google` | `email_code`; 403 `ReauthRequired` lists the account's `methods`) unless device-only; with `Deletion:ConfirmByEmail` emails an en/ar confirm + cancel link, otherwise starts the grace period (`Deletion:GracePeriod`, default 7 days).
- `GET /account/deletion/status`, `POST /account/deletion/resend`, `POST /account/deletion/cancel-pending` — the app's view of a request awaiting email confirmation.
- `GET|POST /deletion/confirm?token=` / `GET|POST /deletion/cancel?token=` — anonymous link endpoints (HTML, or JSON for the app).
- `POST /deletion/cancel` (signed in) — cancel during the grace period.
- `deletion_audit` — requested / resent / cancelled / confirmed / expired per user id; no PII.

