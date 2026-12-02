# API changelog

Contract changes to the published OpenAPI documents (`docs/api/openapi/v1/`).
Newest first. Breaking entries carry `x-balsm-breaking: true` on the operation
and a migration note.

## 2026-12-03 — Auth: `GET /auth/providers` — which social sign-in providers to offer (non-breaking, additive)

New operation `GET /auth/providers` (anonymous) → `200 {"data":{"apple":bool,"google":bool}}`; a provider is `true` only while `SocialSignIn:Enabled` is true and its client id is set, `false`/`false` while the feature is off (never 404, never exposes client ids); `Cache-Control: public, max-age=300`; `429 RateLimitExceeded` (60 per 10 min per IP, own bucket) ([#55](https://github.com/balsm-health/Balsm-API-DotNet/pull/55))
Consumer: `balsm_app` offered-providers rule ([balsm_app#187](https://github.com/balsm-health/balsm_app/pull/187)) ([#55](https://github.com/balsm-health/Balsm-API-DotNet/pull/55))

## 2026-12-01 — Auth: add email + password to an Apple/Google account; name at social sign-up (non-breaking, additive)

New operations `Auth_StartEmailIdentity` — `POST /account/identities/email/start` `{email, language?}` → `200 {"data":{"expires_in_seconds":600}}` | `400 InvalidEmail` | `409 EmailInUse` / `ProviderAlreadyLinked` | `423 AccountLocked` | `429 RateLimitExceeded` ([#53](https://github.com/balsm-health/Balsm-API-DotNet/pull/53))
and `Auth_CompleteEmailIdentity` — `POST /account/identities/email/complete` `{email, code, password}` → `200` (same body as `GET /account/identities`) | `400 WeakPassword` / `InvalidEmail` | `422 InvalidCode` | `409 EmailInUse` / `ProviderAlreadyLinked` | `423` | `429` ([#53](https://github.com/balsm-health/Balsm-API-DotNet/pull/53))
`DELETE /account/identities/{provider}` now also takes `email`, and `can_disconnect` is true for every method while the user has more than one ([#53](https://github.com/balsm-health/Balsm-API-DotNet/pull/53))
`OidcRequest` gains optional `given_name` / `family_name` (`POST /auth/apple`): saved to the profile when the sign-in creates the account, never over a name already set; `POST /auth/google` reads the ID token's name claims the same way ([#53](https://github.com/balsm-health/Balsm-API-DotNet/pull/53))
Consumer: `balsm_app` `AuthApi.startEmailIdentity` / `completeEmailIdentity` / `signInWithApple` ([balsm_app#187](https://github.com/balsm-health/balsm_app/pull/187)) ([#53](https://github.com/balsm-health/Balsm-API-DotNet/pull/53))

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

