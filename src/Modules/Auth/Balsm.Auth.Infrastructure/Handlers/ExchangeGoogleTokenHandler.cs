using Balsm.Auth.Application.Commands;
using Balsm.SharedKernel.Contracts;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Auth.Infrastructure.Services;
using Balsm.Geofence.Domain;
using Balsm.Infrastructure.Audit;
using Balsm.Infrastructure.Auth;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Balsm.Auth.Infrastructure.Handlers;

public sealed class ExchangeGoogleTokenHandler(
    AuthDbContext authDb,
    IUserAccountProvisioner accountProvisioner,
    GoogleOidcValidator googleOidc,
    IGeofenceService geofence,
    JwtService jwt,
    OtpService otp,
    ISocialLinkMailer mailer,
    IAuditLogWriter audit,
    ILogger<ExchangeGoogleTokenHandler> logger) : IRequestHandler<ExchangeGoogleTokenCommand, AuthTokenResult>
{
    public async Task<AuthTokenResult> Handle(ExchangeGoogleTokenCommand cmd, CancellationToken ct)
    {
        if (!googleOidc.IsConfigured) throw new SocialSignInUnavailableException();
        if (await geofence.IsDeniedAsync(cmd.CountryCode, ct))
            throw new GeofenceDeniedException(cmd.CountryCode);

        var payload = await googleOidc.ValidateAsync(cmd.IdToken, ct)
            ?? throw new UnauthorizedAccessException("Google ID token validation failed");
        // The account is keyed on `sub`; the email is a snapshot that may be
        // absent and may change at Google. It never links to another identity
        // by itself: a match is offered, and linking takes a code (SocialLinkHandler).
        var email = string.IsNullOrWhiteSpace(payload.Email) ? null : payload.Email.Trim().ToLowerInvariant();
        const string provider = "google";

        var identity = await authDb.UserIdentities
            .FirstOrDefaultAsync(i => i.Provider == provider && i.ProviderSubject == payload.Subject, ct);

        if (identity is null)
        {
            // Switched off: existing identities keep signing in, nobody new is created.
            if (!cmd.AllowNewAccounts) throw new SocialSignInUnavailableException();
            var signUp = new SocialSignUpRequest(
                provider, payload.Subject, email, payload.EmailVerified, cmd.CountryCode,
                payload.GivenName, payload.FamilyName, null);

            // Google vouches for this address and it already signs in to an account.
            if (payload.EmailVerified && email is not null
                && await SocialLinkTickets.FindEmailIdentityAsync(authDb, email, ct) is { } match)
            {
                // Google runs the mailbox (Gmail, or the address's own Workspace):
                // its word is the mailbox owner's, who can already reset the
                // password, so the account is linked and the owner told. Ops can
                // switch this off (SocialSignIn:AutoLinkGoogleManaged); then it takes a code too.
                if (cmd.AutoLinkGoogleManaged && payload.EmailIsGoogleManaged
                    && await LinkToExistingAsync(match, signUp, cmd, ct) is { } linked)
                    return linked;

                // Any other address, or an account that has another Google: the
                // person chooses, and linking takes a code (SocialLinkHandler).
                throw new AccountLinkRequiredException(await SocialLinkTickets.HoldAsync(authDb, otp, signUp, match, ct));
            }

            return await SocialSignUp.CreateAndSignInAsync(authDb, accountProvisioner, jwt, signUp, cmd.DeviceId, ct);
        }

        identity.RefreshProviderEmail(email);
        if (payload.EmailVerified && email is not null && identity.EmailConfirmedAt is null)
            identity.ConfirmEmail(DateTime.UtcNow);

        var result = SocialSignUp.IssueSession(authDb, jwt, identity.UserId, identity.EmailNormalized, cmd.DeviceId, isNewUser: false);
        await authDb.SaveChangesAsync(ct);
        return result;
    }

    /// Links Google to the account <paramref name="match"/> signs in to and signs in
    /// to it, then emails the account a heads-up. Null when that account already
    /// has another Google (or the subject was connected meanwhile): the caller
    /// offers the choice instead.
    private async Task<AuthTokenResult?> LinkToExistingAsync(
        UserIdentity match, SocialSignUpRequest signUp, ExchangeGoogleTokenCommand cmd, CancellationToken ct)
    {
        AuthTokenResult? session = null;
        var linked = await SocialLinking.AddIdentityAsync(authDb, match.UserId, signUp,
            () => session = SocialSignUp.IssueSession(authDb, jwt, match.UserId, match.EmailNormalized, cmd.DeviceId, isNewUser: false), ct);
        if (linked.IsFailure)
        {
            authDb.ChangeTracker.Clear();
            return null;
        }

        // An account with no name yet takes Google's; a name already set is never replaced.
        await accountProvisioner.SeedNameAsync(match.UserId, signUp.GivenName, signUp.FamilyName, ct);

        logger.LogInformation("Google linked to user {UserId} at sign-in (Google-managed address)", match.UserId);
        await SignInMethodAudit.RecordAsync(audit, logger, match.UserId, SignInMethodAudit.AutoLinked,
            signUp.Provider, SignInMethodAudit.Succeeded, ct);
        try
        {
            await mailer.SendLinkedNoticeAsync(
                match.EmailNormalized!, signUp.Provider, cmd.Language, cmd.DeviceLabel, replaced: false, ct, cmd.TimeZone);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The link stands; the notice is a courtesy and must not undo the sign-in.
            logger.LogWarning("Provider-linked notice for user {UserId} failed: {ExceptionType}", match.UserId, ex.GetType().Name);
        }
        return session! with { LinkedExisting = true };
    }
}
