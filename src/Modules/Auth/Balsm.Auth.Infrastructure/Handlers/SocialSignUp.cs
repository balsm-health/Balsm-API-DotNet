using Balsm.Auth.Application.Commands;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Infrastructure.Auth;
using Balsm.SharedKernel.Contracts;

namespace Balsm.Auth.Infrastructure.Handlers;

/// <summary>A first Apple/Google sign-in that creates an account.</summary>
/// <param name="Email">The provider's address (trimmed, lowercased), if any.</param>
/// <param name="EmailVerified">True when the provider vouched for <paramref name="Email"/>.</param>
/// <param name="AppleRefreshTokenCiphertext">Apple only: the encrypted refresh token, when one was obtained.</param>
internal sealed record SocialSignUpRequest(
    string Provider, string Subject, string? Email, bool EmailVerified, string CountryCode,
    string? GivenName, string? FamilyName, byte[]? AppleRefreshTokenCiphertext);

/// <summary>
/// Creates an account from a first Apple/Google sign-in and signs in to it:
/// the account, the provider's name on the profile (only a new account takes
/// it), the provider identity, a session, and an email sign-in at the address
/// the provider vouched for (skipped when the mailbox is taken). Shared by the
/// sign-in exchanges and the "create a separate account" choice.
/// </summary>
internal static class SocialSignUp
{
    public static async Task<AuthTokenResult> CreateAndSignInAsync(
        AuthDbContext authDb, IUserAccountProvisioner accountProvisioner, JwtService jwt,
        SocialSignUpRequest request, Guid deviceId, CancellationToken ct)
    {
        var userId = await accountProvisioner.ProvisionAsync(request.CountryCode, "en", ct).ConfigureAwait(false);
        await accountProvisioner.SeedNameAsync(userId, request.GivenName, request.FamilyName, ct).ConfigureAwait(false);

        var identity = UserIdentity.Create(userId, request.Provider, request.Subject, request.Email);
        if (request.EmailVerified && request.Email is not null) identity.ConfirmEmail(DateTime.UtcNow);
        if (request.Provider == "apple")
        {
            identity.MarkAppleConsent(DateTime.UtcNow);
            if (request.AppleRefreshTokenCiphertext is not null) identity.SetAppleRefreshToken(request.AppleRefreshTokenCiphertext);
        }
        authDb.UserIdentities.Add(identity);

        var result = IssueSession(authDb, jwt, userId, identity.EmailNormalized, deviceId, isNewUser: true);
        await authDb.SaveChangesAsync(ct).ConfigureAwait(false);

        // An unverified address is never an email sign-in: it would sign in whoever typed it.
        await SocialSignUpEmailIdentity.TryAddAsync(authDb, userId, request.EmailVerified ? request.Email : null, ct)
            .ConfigureAwait(false);
        return result;
    }

    /// <summary>Adds a 30-day refresh token for the device and returns the session. The caller saves.</summary>
    public static AuthTokenResult IssueSession(
        AuthDbContext authDb, JwtService jwt, Guid userId, string? email, Guid deviceId, bool isNewUser)
    {
        var accessToken = jwt.IssueAccessToken(userId, email ?? string.Empty);
        var (refreshRaw, refreshHash) = jwt.IssueRefreshToken();
        authDb.UserRefreshTokens.Add(UserRefreshToken.Create(userId, refreshHash, deviceId, DateTime.UtcNow.AddDays(30)));
        return new AuthTokenResult(accessToken, refreshRaw, userId, isNewUser);
    }
}
