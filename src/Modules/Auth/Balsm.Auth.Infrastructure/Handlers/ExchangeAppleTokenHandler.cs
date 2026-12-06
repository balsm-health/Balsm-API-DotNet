using Balsm.Auth.Application.Commands;
using Balsm.SharedKernel.Contracts;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Geofence.Domain;
using Balsm.Infrastructure.Auth;
using Balsm.Infrastructure.Encryption;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Balsm.Auth.Infrastructure.Handlers;

public sealed class ExchangeAppleTokenHandler(
    AuthDbContext authDb,
    IUserAccountProvisioner accountProvisioner,
    AppleOidcValidator appleOidc,
    AppleTokenClient appleTokens,
    AppleRefreshTokenCipher cipher,
    IGeofenceService geofence,
    JwtService jwt,
    ILogger<ExchangeAppleTokenHandler> logger) : IRequestHandler<ExchangeAppleTokenCommand, AuthTokenResult>
{
    public async Task<AuthTokenResult> Handle(ExchangeAppleTokenCommand cmd, CancellationToken ct)
    {
        if (!appleOidc.IsConfigured) throw new SocialSignInUnavailableException();
        if (await geofence.IsDeniedAsync(cmd.CountryCode, ct))
            throw new GeofenceDeniedException(cmd.CountryCode);

        var payload = await appleOidc.ValidateAsync(cmd.IdToken, ct)
            ?? throw new UnauthorizedAccessException("Apple ID token validation failed");
        if (!AppleIdentitySupport.NonceMatches(cmd.Nonce, payload.Nonce))
            throw new UnauthorizedAccessException("Apple ID token nonce mismatch");

        // Keyed on `sub`. Apple sends the email only sometimes (reliably on the
        // first sign-in), so a token without one leaves the stored snapshot.
        var email = string.IsNullOrWhiteSpace(payload.Email) ? null : payload.Email.Trim().ToLowerInvariant();
        const string provider = "apple";

        var identity = await authDb.UserIdentities
            .FirstOrDefaultAsync(i => i.Provider == provider && i.ProviderSubject == payload.Subject, ct);

        bool isNew = identity is null;
        bool storedNoEmail = false;
        Guid userId;

        if (isNew)
        {
            // Switched off: existing identities keep signing in, nobody new is created.
            if (!cmd.AllowNewAccounts) throw new SocialSignInUnavailableException();
            var provisionedId = await accountProvisioner.ProvisionAsync(cmd.CountryCode, "en", ct);
            userId = provisionedId;
            // Only a new account takes the provider's name: it never replaces
            // one the user chose. Apple sends it on the first authorization only, so the app passes it along.
            await accountProvisioner.SeedNameAsync(userId, cmd.GivenName, cmd.FamilyName, ct);

            identity = UserIdentity.Create(userId, provider, payload.Subject, email);
            if (payload.EmailVerified && email is not null) identity.ConfirmEmail(DateTime.UtcNow);
            authDb.UserIdentities.Add(identity);
        }
        else
        {
            userId = identity!.UserId;
            // Apple can create the account without an address (the first
            // authorization's token carried none); the first one it sends later,
            // in either ID token, completes the sign-up as if it had come then.
            storedNoEmail = identity.EmailNormalized is null;
            identity.RefreshProviderEmail(email);
            if (payload.EmailVerified && email is not null && identity.EmailConfirmedAt is null)
                identity.ConfirmEmail(DateTime.UtcNow);
        }

        // A sign-in is a fresh consent: Apple revoke events older than this are stale.
        identity.MarkAppleConsent(DateTime.UtcNow);
        var exchangedIdToken = await AppleIdentitySupport.CaptureRefreshTokenAsync(
            appleTokens, cipher, logger, identity, cmd.AuthorizationCode, ct);

        // Apple can leave the email claim out of the app's ID token for an Apple
        // ID that authorized Balsm before; the ID token its token endpoint issued
        // for the same authorization still has it. Trusted only after validation
        // and only for the same subject.
        if (email is null && exchangedIdToken is not null)
        {
            var exchanged = await appleOidc.ValidateAsync(exchangedIdToken, ct);
            if (exchanged is not null && exchanged.Subject == payload.Subject && !string.IsNullOrWhiteSpace(exchanged.Email))
            {
                email = exchanged.Email.Trim().ToLowerInvariant();
                identity.RefreshProviderEmail(email);
                if (exchanged.EmailVerified && identity.EmailConfirmedAt is null) identity.ConfirmEmail(DateTime.UtcNow);
            }
        }

        var accessToken = jwt.IssueAccessToken(userId, identity.EmailNormalized ?? string.Empty);
        var (refreshRaw, refreshHash) = jwt.IssueRefreshToken();
        authDb.UserRefreshTokens.Add(UserRefreshToken.Create(userId, refreshHash, cmd.DeviceId, DateTime.UtcNow.AddDays(30)));
        await authDb.SaveChangesAsync(ct);

        // A new account also signs in by email at the address Apple sent: Apple
        // verifies every address it shares, private-relay ones included, and
        // sends it on the first authorization, which is the one that creates;
        // when that one carried none, on the first sign-in that does.
        if (isNew || (storedNoEmail && email is not null)) await SocialSignUpEmailIdentity.TryAddAsync(authDb, userId, email, ct);

        return new AuthTokenResult(accessToken, refreshRaw, userId, isNew);
    }
}
