# Account sign-in methods — Level 4: Dynamic (add email + password)

An account that signs in with Apple or Google adds email + password. Everything
runs in the Auth module (`AuthDbContext`); no other module is involved. The
code is the same mechanism as email sign-in (HMAC-hashed `otp_challenges` row,
ten minutes, five tries, mailbox lockout, per-mailbox / per-IP / global code
budgets), but the email carries the code only: a sign-in link would sign in, or
create a second account, with this address. Mailboxes compare by
`EmailCanonical` (Gmail dots, case and `+tag` ignored). The address, code and
password are never logged.

```mermaid
C4Dynamic
  title Add email + password to the signed-in account

  Container(app, "Balsm app", "Flutter — Account details › Connected accounts")
  Container(ctl, "AccountIdentitiesController", "Balsm.Auth.Api — [Authorize], [SocialSignInRateLimit]")
  Container(handler, "EmailIdentityLinkHandler", "Balsm.Auth.Infrastructure (MediatR)")
  Container(otp, "OtpService", "Balsm.Infrastructure — HMAC codes, Resend email (OtpEmailKind.AddEmail)")
  ContainerDb(db, "AuthDbContext", "user_identities, otp_challenges, account_lockouts")
  System_Ext(mail, "Mailbox", "the address being added")

  Rel(app, ctl, "1. POST /account/identities/email/start {email}")
  Rel(ctl, handler, "2. StartEmailIdentityCommand — 400 InvalidEmail; 409 ProviderAlreadyLinked (user has email) / EmailInUse (mailbox on another account); 429; 423")
  Rel(handler, db, "3. Supersede live challenges for the address; store code hash (no link token)")
  Rel(otp, mail, "4. Code-only email")
  Rel(app, ctl, "5. POST /account/identities/email/complete {email, code, password}")
  Rel(ctl, handler, "6. CompleteEmailIdentityCommand — 400 WeakPassword (< 8, no try spent); same 409s")
  Rel(handler, db, "7. Redeem code (try counted before compare) — 422 InvalidCode; 423 after five failures")
  Rel(handler, db, "8. Transaction: lock the user's identities (FOR UPDATE on Postgres), re-check, insert confirmed email identity + Argon2id hash; mailbox unique index → 409 EmailInUse")
  Rel(ctl, app, "9. 200 sign-in methods (every method disconnectable while another remains)")
```

Disconnecting: `DELETE /account/identities/email` removes the email identity and
its password when another method remains (`409 LastSignInMethod` otherwise).
