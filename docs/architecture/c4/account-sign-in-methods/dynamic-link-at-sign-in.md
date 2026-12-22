# Account sign-in methods — Level 4: Dynamic (link an existing account at sign-in)

A first Apple/Google sign-in may belong to someone who already has a Balsm
account: the provider vouched for an email that already signs in (by
`EmailCanonical`), or Apple hid the address (Hide My Email, or none sent), so
no account can be matched. Instead of silently creating a second account:

- **The address can be trusted to be the mailbox owner's**
  (`SocialAutoLinkRule`, Auth domain): the provider verified it (`email_verified`),
  it is not an Apple private relay, and either Google manages it (Google only:
  verified `@gmail.com`/`@googlemail.com`, or a Workspace account whose `hd` is
  the address's domain) or its canonical domain is on the fixed
  `ConsumerEmailDomains` list (Gmail, iCloud `icloud.com`/`me.com`/`mac.com`,
  Outlook.com `outlook.com`/`hotmail.com`/`live.com`/`msn.com`, Yahoo
  `yahoo.com`/`ymail.com`, `aol.com`, Proton `proton.me`/`protonmail.com`, and a
  few explicitly listed country variants such as `hotmail.co.uk` or `yahoo.fr`;
  whole domains only, no wildcard or suffix matching). Those
  providers never hand a domain to a customer, so a verified address there cannot
  outlive its owner the way a lapsed company domain can. If the account also has
  no other identity of that provider, the exchange (Google **or Apple**, shared
  "Share My Email" address) links the provider to it at once
  (`SocialAutoLink` → `SocialLinking`, under the identity lock; Apple's refresh
  token from the single-use code is stored on the new identity), seeds the
  provider's name only when the account has none, signs in
  (`linked_existing: true`), emails a heads-up (`ProviderLinkedEmail`) and audits
  `SocialLink.AutoLinked`. The mailbox owner can already reset the password from
  it, so this adds no new way in. `SocialSignIn:AutoLinkVerifiedConsumerEmail`
  (default `true`; compose env `SOCIAL_SIGN_IN_AUTO_LINK_CONSUMER_EMAIL`, a GitHub
  variable in the deploy workflows; the older `SocialSignIn:AutoLinkGoogleManaged`
  / `SOCIAL_SIGN_IN_AUTO_LINK_GOOGLE_MANAGED` still decides when the new one is
  unset) switches both providers off: the controller passes it in
  `ExchangeGoogleTokenCommand` / `ExchangeAppleTokenCommand`, and such a match
  then follows the code flow below like any other address.
- **Anything else** (a custom domain, an unverified address, or an account that
  already has an identity of that provider): the exchange creates nothing, stores a
  `social_link_ticket` and answers 409
`AccountLinkRequired`. The person then links the provider to the existing
account after a code emailed to that account, or creates a separate account.
Everything runs in the Auth module (`AuthDbContext`); the Account module is
reached only through `IUserAccountProvisioner` when a separate account is
created. Addresses, codes, names and provider subjects are never logged.

Each outcome writes a platform audit-log row (`IAuditLogWriter`, read back by
`GET /audit`): module `Auth`, target the account id, the request's correlation
id, details `{provider, outcome}`, and action `SocialLink.AutoLinked`,
`SocialLink.LinkedByCode`, `SocialLink.ProviderReplaced`,
`SocialLink.SeparateAccountCreated` or `SocialLink.Paused` (outcome `denied`).
Connecting or disconnecting a method from settings writes `Identity.Connected` /
`Identity.Disconnected`. The row never holds an address, name, code, ticket or
provider subject.

The ticket is a random 32-byte token; only its HMAC hash is stored. It lives ten
minutes and is used once. It carries what the later step needs and Apple gives
only once: the name, and the refresh token from the single-use authorization
code (exchanged at sign-in, encrypted). Both are dropped when the ticket is
used. Three wrong codes end the ticket and pause linking to that account for
15 minutes across tickets (email sign-in keeps working). For a hidden-email
ticket the person names the address; an address with no account gets the same
200 and no email, so the endpoint reveals nothing about which addresses exist.

```mermaid
C4Dynamic
  title Link Apple/Google to an existing account at sign-in

  Container(app, "Balsm app", "Flutter — Welcome › Continue with Google/Apple")
  Container(ctl, "AuthController", "Balsm.Auth.Api — anonymous, [SocialSignInRateLimit]")
  Container(exchange, "ExchangeGoogle/AppleTokenHandler", "Balsm.Auth.Infrastructure (MediatR)")
  Container(link, "SocialLinkHandler", "Balsm.Auth.Infrastructure (MediatR)")
  ContainerDb(audit, "PlatformDbContext", "audit_logs via IAuditLogWriter")
  Container(mailer, "SocialLinkMailer", "OtpService — OtpEmailKind.LinkProvider, ProviderLinkedEmail")
  ContainerDb(db, "AuthDbContext", "user_identities, social_link_ticket, user_refresh_tokens")
  System_Ext(mail, "Mailbox", "the existing account's email sign-in address")

  Rel(app, ctl, "1. POST /auth/google | /auth/apple (unknown sub)")
  Rel(exchange, db, "2a. Verified Google-managed or consumer-domain match, no other identity of the provider, AutoLinkVerifiedConsumerEmail on → insert identity (Apple: refresh token) on that account, session; heads-up email; audit AutoLinked; 200 linked_existing")
  Rel(exchange, db, "2b. Other match, or Apple hid it → insert ticket (token hash, Apple refresh token, name)")
  Rel(ctl, app, "3. 409 AccountLinkRequired {ticket, reason, email, account_since, sign_in_methods, provider_already_linked}")
  Rel(app, ctl, "4. POST /auth/social/link/code {ticket, email?}")
  Rel(link, mailer, "5. Code-only email to the account (none when a hidden-email address has no account)")
  Rel(mailer, mail, "6. 6-digit code")
  Rel(app, ctl, "7. POST /auth/social/link/verify {ticket, code}")
  Rel(link, db, "8. Try counted before compare; transaction: lock identities, replace a different identity of the provider (Apple grant revoked first), insert, use ticket, refresh token")
  Rel(mailer, mail, "9. Heads-up: provider linked, how to undo")
  Rel(link, audit, "10. Audit row: LinkedByCode | ProviderReplaced | SeparateAccountCreated | Paused (no address, code or ticket)")
  Rel(app, ctl, "7'. or POST /auth/social/link/separate {ticket} → new account (is_new_user true)")
```

Failure modes: 400 with `error.fields` when the request is malformed
(FluentValidation in the controller, before any ticket is read: ticket, 6-digit
code after `OtpCode.Normalize`, email, device id, label/language/time-zone
lengths), 410 `LinkExpired` (unknown, used or expired ticket), 401
`InvalidCode` + `attempts_left`, 423 `AccountLocked` + `Retry-After` (third wrong
code, or linking to that account paused), 429 (one code per 30 s, five per
ticket, or the per-IP social bucket), 409 `IdentityInUse` (the provider account was
connected elsewhere meanwhile), 404 on `separate` while `SocialSignIn:Enabled` is
false.
