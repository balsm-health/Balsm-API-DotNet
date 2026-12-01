# API changelog

Contract changes to the published OpenAPI documents (`docs/api/openapi/v1/`).
Newest first. Breaking entries carry `x-balsm-breaking: true` on the operation
and a migration note.

## 2026-12-01 — Deletion: configurable grace period (non-breaking)

No contract change. `grace_until` (intake, confirm, status) is now
`Deletion:GracePeriod` after confirmation instead of a fixed 7 days: 7 days in
production, 5 minutes on staging and local dev, where the purge runs every
minute. Clients must show `grace_until` rather than assume 7 days. [#52](https://github.com/balsm-health/Balsm-API-DotNet/pull/52)

## 2026-12-01 — Deletion: status, resend, re-authentication, cancel link (breaking for intake/immediate)

New authenticated `GET /account/deletion/status` (`state`: `none` |
`awaiting_email_confirmation` | `scheduled`; masked `email_sent_to`,
`expires_at`, `grace_until`), `POST /account/deletion/resend` (`200`; `404
NoPendingConfirmation`; `429` after 3 per hour) and `POST
/account/deletion/cancel-pending` (`200`, `state: none`). [#52](https://github.com/balsm-health/Balsm-API-DotNet/pull/52)
Breaking: `POST /deletion/intake` and `POST /deletion/immediate` require a
`reauth` object (`password` | `apple` with `id_token` + `nonce` | `google` with
`id_token`) unless the account has no identity to re-enter; `403
ReauthRequired` / `ReauthFailed`, `429` after 5 failures in 15 minutes.
Migration: the app shows a re-auth sheet before deleting. [#52](https://github.com/balsm-health/Balsm-API-DotNet/pull/52)
New anonymous `GET|POST /deletion/cancel?token=` (emailed "Didn't request
this?" link); `POST /deletion/cancel` without a token still cancels the signed-in
caller's grace period. `POST /deletion/confirm` answers JSON (`200` status
shape, `410 LinkExpired|LinkInvalid`) when the request sends or accepts
`application/json`, and takes the token as `token` (query or JSON body; `t`
still accepted). Emailed links now use `?token=`. [#52](https://github.com/balsm-health/Balsm-API-DotNet/pull/52)
Consumer: `balsm_app` delete-account screen and universal-link handler. [#52](https://github.com/balsm-health/Balsm-API-DotNet/pull/52)

## 2026-12-01 — Deletion: email confirmation and immediate deletion (non-breaking)

`POST /deletion/intake` response gains `confirmation` (`"email"` | `"none"`).
With `Deletion:ConfirmByEmail` on (production), it is `"email"` and
`grace_until` is `null` until the emailed link is confirmed; clients that read
only `grace_until` must treat `null` as "awaiting email confirmation".
New anonymous `GET /deletion/confirm?t=` (landing page) and `POST
/deletion/confirm?t=` (redeems the single-use token; `200`, `410`, `429`).
New authenticated `POST /deletion/immediate` (`204`; `404` unless
`Deletion:AllowImmediate`, which production never sets). [#52](https://github.com/balsm-health/Balsm-API-DotNet/pull/52)

## 2026-11-28 — Auth: social sign-in switch-off keeps existing users (non-breaking)

`POST /auth/google` and `POST /auth/apple`: while `SocialSignIn:Enabled` is
false an existing Apple/Google identity now signs in (`200`); only a sign-in
that would create an account returns `404`, as does a provider whose client id
is not configured. `POST /auth/google` now declares `401` (invalid ID token).
`POST /auth/apple/notifications` is processed whatever `SocialSignIn:Enabled`
says; its `404` now means `Apple:ClientId` is not configured. `OidcRequest.country_code`
is no longer listed as required in the schema (it never was at binding: the
action's own `400 CountryCodeRequired` still applies).
Consumer: `balsm_app` `AuthApi.signInWithGoogle` / `signInWithApple`.

## 2026-11-28 — Auth: Apple server-to-server notifications (non-breaking, additive)

New operation `Auth_AppleServerNotification` — `POST /auth/apple/notifications`
(`all.json`). Called by Apple, not by the app: anonymous, authenticated by the
Apple-signed `payload` JWT. `200` for a valid payload (unknown `sub` or event
type included), `400` when the JWT fails validation, `404` when
`Apple:ClientId` is not configured, `429` per-IP rate limit. Consumer: Apple
(URL registered in the Apple Developer portal). Contract:
`docs/architecture/c4/apple-sign-in/`.

## 2026-11-28 — Auth: Apple sign-in nonce + authorization code (behavioral)

`POST /auth/apple` (`all.json`): `nonce` is now required — the
raw value whose SHA-256 hex must equal the ID token's `nonce` claim; missing or
mismatched returns `401` (now declared). `authorization_code` is exchanged with
Apple for a refresh token kept encrypted for revocation at account deletion; a
failed exchange never fails sign-in. No schema change (both fields already
existed). The endpoint is off (`SocialSignIn:Enabled`), so no client is
affected yet. Consumer: `balsm_app` `AuthApi.signInWithApple`.

