using Balsm.Auth.Application.Commands;
using Balsm.SharedKernel.Contracts;
using Balsm.Auth.Domain.ValueObjects;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Auth.Infrastructure.Services;
using Balsm.Geofence.Domain;
using Balsm.Infrastructure.Audit;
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
    OtpService otp,
    ISocialLinkMailer mailer,
    IAuditLogWriter audit,
    ILogger<ExchangeAppleTokenHandler> logger) : IRequestHandler<ExchangeAppleTokenCommand, AuthTokenResult>
{
    private const string Provider = "apple";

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
        var email = Normalize(payload.Email);
        var identity = await authDb.UserIdentities
            .FirstOrDefaultAsync(i => i.Provider == Provider && i.ProviderSubject == payload.Subject, ct);

        if (identity is null) return await FirstSignInAsync(cmd, payload, email, ct);

        var userId = identity.UserId;
        // Apple can create the account without an address (the first
        // authorization's token carried none); the first one it sends later,
        // in either ID token, completes the sign-up as if it had come then.
        var storedNoEmail = identity.EmailNormalized is null;
        identity.RefreshProviderEmail(email);
        if (payload.EmailVerified && email is not null && identity.EmailConfirmedAt is null)
            identity.ConfirmEmail(DateTime.UtcNow);

        // A sign-in is a fresh consent: Apple revoke events older than this are stale.
        identity.MarkAppleConsent(DateTime.UtcNow);
        var exchangedIdToken = await AppleIdentitySupport.CaptureRefreshTokenAsync(
            appleTokens, cipher, logger, identity, cmd.AuthorizationCode, ct);

        if (email is null && await ExchangedEmailAsync(exchangedIdToken, payload.Subject, ct) is { } exchanged)
        {
            email = exchanged.Email;
            identity.RefreshProviderEmail(email);
            if (exchanged.Verified && identity.EmailConfirmedAt is null) identity.ConfirmEmail(DateTime.UtcNow);
        }

        var result = SocialSignUp.IssueSession(authDb, jwt, userId, identity.EmailNormalized, cmd.DeviceId, isNewUser: false);
        await authDb.SaveChangesAsync(ct);

        // When the account was created without an address, the first one Apple
        // sends becomes its email sign-in, as it would have at sign-up.
        if (storedNoEmail && email is not null) await SocialSignUpEmailIdentity.TryAddAsync(authDb, userId, email, ct);
        return result;
    }

    private async Task<AuthTokenResult> FirstSignInAsync(
        ExchangeAppleTokenCommand cmd, AppleTokenPayload payload, string? email, CancellationToken ct)
    {
        // Switched off: existing identities keep signing in, nobody new is created.
        if (!cmd.AllowNewAccounts) throw new SocialSignInUnavailableException();

        // The code is single-use and short-lived, so it is exchanged now even
        // when the account is decided later: the refresh token waits on the ticket.
        var (appleToken, exchangedIdToken) = await AppleIdentitySupport.ExchangeCodeAsync(
            appleTokens, cipher, logger, Guid.Empty, cmd.AuthorizationCode, ct);

        // Apple can leave the email claim out of the app's ID token for an Apple
        // ID that authorized Balsm before; the ID token its token endpoint issued
        // for the same authorization still has it. Trusted only after validation
        // and only for the same subject.
        var verified = payload.EmailVerified;
        var isPrivate = payload.IsPrivateEmail;
        if (email is null && await ExchangedEmailAsync(exchangedIdToken, payload.Subject, ct) is { } exchanged)
            (email, verified, isPrivate) = (exchanged.Email, exchanged.Verified, exchanged.IsPrivate);

        // Which kind of address Apple shared decides the path; logged as flags only, never the address.
        logger.LogInformation(
            "Apple first sign-in: email {HasEmail}, private {IsPrivate}, relay {IsRelay}, verified {Verified}, from code exchange {FromExchange}",
            email is not null, isPrivate, email?.EndsWith("@privaterelay.appleid.com", StringComparison.OrdinalIgnoreCase) == true,
            verified, payload.Email is null && email is not null);

        // Apple verifies every address it shares, private-relay ones included.
        var signUp = new SocialSignUpRequest(
            Provider, payload.Subject, email, verified || email is not null, cmd.CountryCode,
            cmd.GivenName, cmd.FamilyName, appleToken);

        // Hide My Email (or no address at all) can match no account, so the
        // person is asked whether they already have one.
        if (SocialLinkTickets.IsHiddenAppleEmail(email, isPrivate))
            throw new AccountLinkRequiredException(await SocialLinkTickets.HoldAsync(authDb, otp, signUp, null, ct));
        if (await SocialLinkTickets.FindEmailIdentityAsync(authDb, email!, ct) is { } match)
        {
            // A shared address Apple verified, at a consumer provider that never hands
            // its domain to a customer (iCloud, Gmail, Outlook…): it is the mailbox
            // owner's, who can already reset the password, so the account is linked
            // and the owner told. Ops can switch this off
            // (SocialSignIn:AutoLinkVerifiedConsumerEmail); then it takes a code too.
            if (cmd.AutoLinkVerifiedConsumerEmail
                && SocialAutoLinkRule.Allows(email, verified, isPrivate, providerManagesMailbox: false)
                && await SocialAutoLink.LinkToExistingAsync(
                    new(authDb, accountProvisioner, jwt, mailer, audit, logger), match, signUp,
                    new(cmd.DeviceId, cmd.Language, cmd.DeviceLabel, cmd.TimeZone), ct) is { } linked)
                return linked;

            // A custom domain, or an account that has another Apple: the person
            // chooses, and linking takes a code (SocialLinkHandler).
            throw new AccountLinkRequiredException(await SocialLinkTickets.HoldAsync(authDb, otp, signUp, match, ct));
        }

        return await SocialSignUp.CreateAndSignInAsync(authDb, accountProvisioner, jwt, signUp, cmd.DeviceId, ct);
    }

    private async Task<(string Email, bool Verified, bool IsPrivate)?> ExchangedEmailAsync(
        string? exchangedIdToken, string subject, CancellationToken ct)
    {
        if (exchangedIdToken is null) return null;
        var exchanged = await appleOidc.ValidateAsync(exchangedIdToken, ct);
        if (exchanged is null || exchanged.Subject != subject || Normalize(exchanged.Email) is not { } address) return null;
        return (address, exchanged.EmailVerified, exchanged.IsPrivateEmail);
    }

    private static string? Normalize(string? email) =>
        string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLowerInvariant();
}
