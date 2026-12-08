using Balsm.Auth.Application.Commands;
using Balsm.SharedKernel.Contracts;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Geofence.Domain;
using Balsm.Infrastructure.Auth;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Balsm.Auth.Infrastructure.Handlers;

public sealed class ExchangeGoogleTokenHandler(
    AuthDbContext authDb,
    IUserAccountProvisioner accountProvisioner,
    GoogleOidcValidator googleOidc,
    IGeofenceService geofence,
    JwtService jwt,
    OtpService otp) : IRequestHandler<ExchangeGoogleTokenCommand, AuthTokenResult>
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

            // Google vouches for this address and it already signs in to an
            // account: hold the sign-in back and let the person choose.
            if (payload.EmailVerified && email is not null
                && await SocialLinkTickets.FindEmailIdentityAsync(authDb, email, ct) is { } match)
                throw new AccountLinkRequiredException(await SocialLinkTickets.HoldAsync(authDb, otp, signUp, match, ct));

            return await SocialSignUp.CreateAndSignInAsync(authDb, accountProvisioner, jwt, signUp, cmd.DeviceId, ct);
        }

        identity.RefreshProviderEmail(email);
        if (payload.EmailVerified && email is not null && identity.EmailConfirmedAt is null)
            identity.ConfirmEmail(DateTime.UtcNow);

        var result = SocialSignUp.IssueSession(authDb, jwt, identity.UserId, identity.EmailNormalized, cmd.DeviceId, isNewUser: false);
        await authDb.SaveChangesAsync(ct);
        return result;
    }
}
