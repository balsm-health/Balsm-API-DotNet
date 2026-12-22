# Account sign-in methods — Level 4: Dynamic (name at social sign-up)

When Apple or Google sign-in creates an account, the name the provider gave is
put on the profile. Apple sends the name to the app only on the first
authorization and never in the ID token, so the app passes `given_name` /
`family_name` in the request; Google's comes from the ID token's `given_name` /
`family_name` claims. Auth reaches the Account module only through the
SharedKernel contract `IUserAccountProvisioner` (no cross-module project
reference). A name already on the profile is never replaced, and a returning
sign-in never writes it. Neither provider gives a phone number, so phone stays empty.

```mermaid
C4Dynamic
  title Name at social sign-up

  Container(app, "Balsm app", "Flutter")
  Container(ctl, "AuthController", "Balsm.Auth.Api")
  Container(exchange, "ExchangeApple/GoogleTokenHandler", "Balsm.Auth.Infrastructure (MediatR)")
  Container(prov, "UserAccountProvisioner", "Balsm.Account.Infrastructure — IUserAccountProvisioner")
  ContainerDb(accountDb, "AccountDbContext", "user_accounts.first_name / last_name / display_name")

  Rel(app, ctl, "1. POST /auth/apple {…, given_name, family_name} | POST /auth/google {id_token}")
  Rel(ctl, exchange, "2. Exchange command (Apple carries the name; Google reads it from the token)")
  Rel(exchange, prov, "3. New subject only: ProvisionAsync, then SeedNameAsync(first, last)")
  Rel(prov, accountDb, "4. UserAccount.SeedName: only when no first/last/display name; trimmed, cut to 64")
```
