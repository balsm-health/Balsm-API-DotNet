# API changelog

Contract changes to the published OpenAPI documents (`docs/api/openapi/v1/`).
Newest first. Breaking entries carry `x-balsm-breaking: true` on the operation
and a migration note.

## 2026-12-10 — Auth: verified consumer-provider addresses link at sign-in, Apple included (behavior change, non-breaking for the contract)

A first `POST /auth/google` or `POST /auth/apple` whose provider-verified address already signs in to an account, and is not an Apple private relay, now links to that account without the emailed code when the address is Google-managed (Google only: Gmail, or the address's own Workspace) **or** its domain is on a fixed list of consumer mailbox providers that never hand a domain to a customer: `gmail.com`, `googlemail.com`, `icloud.com`, `me.com`, `mac.com`, `outlook.com`, `hotmail.com`, `live.com`, `msn.com`, `yahoo.com`, `ymail.com`, `aol.com`, `proton.me`, `protonmail.com`, plus `hotmail.co.uk`, `hotmail.fr`, `hotmail.de`, `hotmail.it`, `hotmail.es`, `live.co.uk`, `live.fr`, `yahoo.co.uk`, `yahoo.fr`, `yahoo.de` (whole domains, no suffix matching). The account must have no other identity of that provider; otherwise the `409 AccountLinkRequired` code flow applies as before. The answer is `200` with `is_new_user: false` and `linked_existing: true` (now also on `POST /auth/apple`), the account gets the "provider linked" heads-up email and a `SocialLink.AutoLinked` audit row; Apple's name seeds the profile only when it has none, and Apple's refresh token is kept as at any first sign-in. Custom domains still answer `409` (`reason: email_match`); Hide My Email still answers `409` (`reason: hidden_email`). The switch is now `SocialSignIn:AutoLinkVerifiedConsumerEmail` (default `true`; env `SOCIAL_SIGN_IN_AUTO_LINK_CONSUMER_EMAIL`) and governs both providers; when it is unset the older `SocialSignIn:AutoLinkGoogleManaged` / `SOCIAL_SIGN_IN_AUTO_LINK_GOOGLE_MANAGED` still decides. `given_name` / `family_name` descriptions on the sign-in request mention the linked-account case. Apps should treat `linked_existing` on `POST /auth/apple` like on `/auth/google` ([#PR_NUMBER](https://github.com/balsm-health/Balsm-API-DotNet/pull/PR_NUMBER))

## 2026-12-10 — Auth: `SocialSignIn:AutoLinkGoogleManaged` switch (non-breaking, config only)

No contract change. With `SocialSignIn:AutoLinkGoogleManaged` (default `true`; env `SOCIAL_SIGN_IN_AUTO_LINK_GOOGLE_MANAGED`) set to `false`, `POST /auth/google` no longer links a Gmail/Workspace match at once: it answers `409 AccountLinkRequired` (`reason: email_match`) and linking takes the emailed code, like any other address ([#70](https://github.com/balsm-health/Balsm-API-DotNet/pull/70))

## 2026-12-10 — Auth: account-link requests validated up front (non-breaking: the endpoints are unreleased)

`POST /auth/social/link/code`, `/verify` and `/separate` reject a malformed request with `400 {"error":{"code":"<first failure>","fields":[{"field","code","message"}]}}`, listing every failure at once: `InvalidTicket` (empty or over 128 characters), `InvalidCodeFormat` (not 6 digits once spaces/dashes are dropped and Arabic-Indic digits read as ASCII; does not use one of the ticket's tries), `InvalidEmail` (malformed or over 254 characters), `DeviceIdRequired`, `InvalidDeviceLabel` (over 128), `InvalidLanguage` (over 64), `InvalidTimeZone` (over 64). The existing `400 InvalidEmail` keeps its code ([#70](https://github.com/balsm-health/Balsm-API-DotNet/pull/70))

## 2026-12-10 — Auth: sign-in method changes are audited (non-breaking)

No contract change. Linking Google/Apple at sign-in (automatic or with the emailed code), replacing an account's previous Google/Apple, creating a separate account from a held-back sign-in, pausing linking after three wrong codes, and connecting or disconnecting a sign-in method in settings each write a platform audit-log entry (`GET /audit`, module `Auth`, actions `SocialLink.*` / `Identity.Connected|Disconnected`) with the account id, provider, outcome and correlation id, never an address, name, code, ticket or provider subject ([#70](https://github.com/balsm-health/Balsm-API-DotNet/pull/70))

## 2026-12-09 — Auth: `time_zone` for the provider-linked email (non-breaking, additive)

`POST /auth/google`, `POST /auth/apple` and `POST /auth/social/link/verify` accept an optional `time_zone` (the device's IANA zone, e.g. `Africa/Cairo`). The "Google/Apple was linked" and "Your Google sign-in changed" security emails show the time in that zone; without one, or with an unknown one, they show UTC and say so ([#56](https://github.com/balsm-health/Balsm-API-DotNet/pull/56))

## 2026-12-08 — Auth: link Apple/Google to an existing account at sign-in (**breaking** for first sign-ins)

`POST /auth/google` and `POST /auth/apple` carry `x-balsm-breaking: true` (with `x-balsm-breaking-since: 2026-12-08` and a one-line `x-balsm-breaking-note`), emitted from `[BreakingChange]` on the actions ([#70](https://github.com/balsm-health/Balsm-API-DotNet/pull/70)).

`POST /auth/google` and `POST /auth/apple` no longer create a second account when the first sign-in's verified email already signs in to a Balsm account, nor when Apple hides the address (Hide My Email, or no email). When Google manages the address (verified `@gmail.com`/`@googlemail.com`, or a Workspace account whose `hd` is the address's domain) and the account has no other Google, `POST /auth/google` links Google to that account and signs in to it: `200` with `is_new_user: false` and new `linked_existing: true`, and the account is emailed a heads-up. Otherwise they create nothing and answer `409 {"error":{"code":"AccountLinkRequired","link":{ticket, reason, provider, email, account_since, sign_in_methods, has_password, provider_already_linked, linked_provider_email, expires_in_seconds}}}` (`reason`: `email_match` or `hidden_email`). New anonymous endpoints take the `ticket` (10 minutes, one use): `POST /auth/social/link/code` emails a 6-digit code to the existing account (for `hidden_email`, to the account of the `email` the person names; an address with no account gets the same `200` and no email), `POST /auth/social/link/verify` links (replacing a different Google/Apple the account already had; `provider_already_linked` in the offer says so) and returns that account's session (`401 InvalidCode` + `attempts_left`; `423` after three wrong codes, pausing linking to that account for 15 minutes), `POST /auth/social/link/separate` creates the separate account as before. Migration: apps must handle the 409; until they do, such a first sign-in fails instead of creating a duplicate account. Returning sign-ins and first sign-ins with an unknown, shared email are unchanged ([#56](https://github.com/balsm-health/Balsm-API-DotNet/pull/56))

## 2026-12-05 — Auth: Apple email from the code-exchange ID token (non-breaking)

No contract change. When the app's Apple ID token carries no email (an Apple ID that authorized Balsm before), `POST /auth/apple` validates the ID token Apple's token endpoint returns for the same `authorization_code` and, for the same subject, takes the email from it: the Apple identity gets its snapshot and a new account its `email` identity ([#66](https://github.com/balsm-health/Balsm-API-DotNet/pull/66))

## 2026-12-05 — Auth: Apple email sign-in when the address arrives late; `GET /account/self` 401 for a deleted account (non-breaking)

No contract change. An Apple account created from a token without an email now gets its confirmed, password-less `email` identity on the first later `POST /auth/apple` whose token carries an address (same skip rules as at sign-up) ([#65](https://github.com/balsm-health/Balsm-API-DotNet/pull/65))
`GET /account/self` with a valid token for an account that no longer exists answers `401` instead of `409` ([#65](https://github.com/balsm-health/Balsm-API-DotNet/pull/65))

## 2026-12-04 — Auth: `POST /auth/password` keeps the caller's session; changing needs the current password (non-breaking for first-time set)

Body: `{"password":"…","current_password":"…"?,"device_id":"<uuid>"?}`. `device_id` (the same one used at sign-in) keeps that device's refresh tokens alive while every other session's are revoked; without it all are revoked as before. When the email identity already has a password, `current_password` is required: `403 {"error":{"code":"CurrentPasswordRequired"}}` when missing, `403 CurrentPasswordInvalid` when wrong, and wrong guesses count towards the password sign-in lock (`423 AccountLocked` + `Retry-After`). First-time set (`has_password: false`) needs neither. Apps that already change a password must now send `current_password` ([#66](https://github.com/balsm-health/Balsm-API-DotNet/pull/66))

## 2026-12-04 — Auth: `has_password` on each sign-in method (non-breaking, additive)

Each item of `GET /account/identities` (and of the lists returned by `POST /account/identities/google|apple|email/complete` and `DELETE /account/identities/{provider}`) gains `has_password: boolean`: `true` only for the `email` provider when a password is set, always `false` for `apple` and `google`. Nothing else about the password is exposed. The app offers "Set password" when the `email` row has `has_password: false` (e.g. after a Google/Apple sign-up) and sets it with `POST /auth/password` ([#66](https://github.com/balsm-health/Balsm-API-DotNet/pull/66))

## 2026-12-04 — Auth: emailed codes accepted as shown in the email (non-breaking)

No contract change. `code` on `POST /auth/password/reset`, `POST /auth/otp/verify`, `POST /account/identities/email/complete` and deletion re-authentication is now read the way people enter it: spaces (including no-break/thin spaces) and dashes are ignored and Arabic-Indic digits read as ASCII, so a code pasted from the email's `482 913` display matches. Previously the gap made a correct code a `401` (and spent one of the challenge's tries) ([#66](https://github.com/balsm-health/Balsm-API-DotNet/pull/66))
## 2026-12-04 — Auth: new Google/Apple accounts also get an email sign-in (non-breaking)

No contract change. When `POST /auth/google` or `POST /auth/apple` creates an account (`is_new_user: true`) and the provider vouches for an email (Google `email_verified`; any Apple address, private relay included), the account also gets a confirmed, password-less `email` identity for that address: `GET /account/identities` lists `email` beside the social row, both with `can_disconnect: true`, and email-code / magic-link sign-in for the address opens the same account. Skipped when the mailbox already signs in to another account (sign-in still succeeds); never on returning sign-ins or connects. `POST /account/identities/email/start|complete` answers `ProviderAlreadyLinked` for these accounts; add a password with `POST /auth/password` instead ([#58](https://github.com/balsm-health/Balsm-API-DotNet/pull/58))

## 2026-12-03 — Auth: `GET /auth/providers` — which social sign-in providers to offer (non-breaking, additive)

New operation `GET /auth/providers` (anonymous) → `200 {"data":{"apple":bool,"google":bool}}`; a provider is `true` only while `SocialSignIn:Enabled` is true and its client id is set, `false`/`false` while the feature is off (never 404, never exposes client ids); `Cache-Control: public, max-age=300`; `429 RateLimitExceeded` (60 per 10 min per IP, own bucket) ([#55](https://github.com/balsm-health/Balsm-API-DotNet/pull/55))
Consumer: `balsm_app` offered-providers rule ([balsm_app#187](https://github.com/balsm-health/balsm_app/pull/187)) ([#55](https://github.com/balsm-health/Balsm-API-DotNet/pull/55))

## 2026-12-03 — Deletion: re-authenticate by emailed code; `ReauthRequired` lists methods (breaking for code-only email accounts)

New operation `Deletion_SendReauthCode` — `POST /account/deletion/reauth-code` (authenticated) emails a single-use six-digit code (10 minutes; a new one replaces the last) to the account's email identity, else its Apple/Google sign-in email (Apple private relay included), en/ar by `Accept-Language`, no sign-in link → `200 {"data":{"sent_to":"m***@p***.com","expires_in_seconds":600}}` | `404 NoEmailOnFile` | `429 RateLimitExceeded` + `Retry-After` after 3 per 15 minutes per user [#52](https://github.com/balsm-health/Balsm-API-DotNet/pull/52)
`reauth` on `POST /deletion/intake` and `POST /deletion/immediate` accepts `{"method":"email_code","code":"123456"}`; wrong codes count towards the existing 5-per-15-minutes failure limit [#52](https://github.com/balsm-health/Balsm-API-DotNet/pull/52)
`403 ReauthRequired` now lists what the account can use: `{"error":{"code":"ReauthRequired","methods":["password","apple","google","email_code"]}}` (`password` only with a password set, `apple`/`google` only when linked, `email_code` whenever an email is on file); `ReauthFailed` carries no `methods` [#52](https://github.com/balsm-health/Balsm-API-DotNet/pull/52)
Breaking: email accounts without a password are no longer exempt and get `403 ReauthRequired` with `methods: ["email_code"]`; only device-only accounts are exempt. Migration: build the re-auth sheet from `methods` and offer "Email me a code" for `email_code` [#52](https://github.com/balsm-health/Balsm-API-DotNet/pull/52)
Consumer: `balsm_app` delete-account re-auth sheet ([balsm_app#185](https://github.com/balsm-health/balsm_app/pull/185)) [#52](https://github.com/balsm-health/Balsm-API-DotNet/pull/52)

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

## 2026-11-25 — Platform: pregnancy week artwork moves to the shared media contract (BREAKING)

`BabyDto.illustration` (`IllustrationDto`: `key`, `credit`, `source_url`,
`image_url`, `image_url_dark`) is removed and replaced by `BabyDto.media`
(`MediaDto`, `Balsm.SharedKernel.Media`): `kind` (`image`), `alt` (in the
request's language), `credit` (still a key of `illustration_credits`),
`source_url`, `axes` (`MediaAxisDto`: `id`, `source` `app`|`user`, and for user
axes `label`, `options` (`MediaOptionDto`), `default`) and `renditions`
(`MediaRenditionDto`: `when`, `url`, `mime`, `width`, `height`, `bytes`,
`thumbnail` (`MediaFileDto`) or null). Weeks 6, 7, 8, 10 and 12 carry one
`theme` app axis with a `{theme: light}` and a `{theme: dark}` JPEG rendition;
renditions for another `locale` are dropped per `lang`. Content version
`who-egmohp-2026-11-25.6`. Contract:
`docs/superpowers/specs/2026-11-25-media-variants.md`.

Migration: read `baby.media` instead of `baby.illustration`; the light image is
the rendition whose `when.theme` is `light` (was `image_url`), the dark one
`when.theme` `dark` (was `image_url_dark`); `credit` and `source_url` keep their
meaning; `key` is gone. A client of the old shape gets `illustration` missing
(no artwork) rather than an error, and the new content version invalidates any
stored copy. Consumer: `balsm_app` `ContentApi` (bumps its storage key with
it).

## 2026-11-25 — Platform: pregnancy week artwork comes from the CDN (non-breaking, additive)

`IllustrationDto` gains `image_url` and `image_url_dark`: the week's artwork on
`cdn.balsm.health` (light and dark background), so the app no longer has to
ship the images. Content version `who-egmohp-2026-11-24.5`; weeks 6, 7, 8, 10
and 12 carry artwork.

## 2026-11-24 — Platform: pregnancy guidance is served one language at a time, with sources, sizes, labels, topics and artwork

`Platform_GetPregnancyWeeks` takes `lang` (`en` or `ar`; anything else gets
English) and returns every text as a plain string in that language instead of
an `{en, ar}` pair, with Arabic written as UTF-8 rather than `\u` escapes —
about 25 KB in English and 31 KB in Arabic against 70 KB for both;
`data.language` names it, and
each language has its own `ETag`. The copy is sourced (`version`
`who-egmohp-2026-11-24.4`) and the document adds: `symptom_guide`
(`SymptomDto`: label, self-care, when to call the doctor); `labels` (the guide's own
wording, with `{n}`/`{thing}`/`{value}`/`{week}` placeholders), `sources`
(`ContentSourceDto`), `danger_sign_labels`, `test_labels`, `topic_labels`,
`illustration_credits` (`IllustrationCreditDto`); per week `summary`, `symptoms`, `feelings`, `tips`, `tests_due`,
`danger_signs`, `topics`, `sources` and `baby` (`BabyDto`: `fact`,
`fetal_size` with nullable figures, `illustration` or null, `sources`).

The text fields changing from `{en, ar}` to strings would break a client of
the 2026-11-04 shape; none shipped (the only consumer, `balsm_app`
`ContentApi`, changes with it, behind `mother_child`), so no migration is
needed.

## 2026-11-04 — Platform: pregnancy guidance content (non-breaking, additive)

New operation `Platform_GetPregnancyWeeks` — `GET /api/v1/content/pregnancy-weeks`
(`all.json`; host controller, no module document). Authenticated; `ETag` +
`If-None-Match` → `304`. Placeholder copy from a static file for now. Consumer:
`balsm_app` `ContentApi`. Contract: `docs/architecture/c4/pregnancy-guidance/`.

## 2026-11-04 — Identity: family links (non-breaking, additive)

New operations under `/api/v1/family-links` (`identity.json`):
`Identity_CreateFamilyLink`, `Identity_ListIncomingFamilyLinks`,
`Identity_ListOutgoingFamilyLinks`, `Identity_GetFamilyLink`,
`Identity_ApproveFamilyLink`, `Identity_DeclineFamilyLink`,
`Identity_DeleteFamilyLink`, `Identity_UpdateFamilyLinkKey`,
`Identity_UpsertFamilyLinkCard`, `Identity_GetFamilyLinkCard`,
`Identity_DeleteFamilyLinkCard`. Consumer: `balsm_app` `FamilyLinksApi`.
Contract: `docs/architecture/c4/family-link/dynamic-link.md` and
`dynamic-emergency-share.md`.
