using System.Security.Cryptography;
using System.Text;
using Balsm.Auth.Domain.Entities;
using Balsm.Infrastructure.Auth;
using Balsm.Infrastructure.Encryption;
using Microsoft.Extensions.Logging;

namespace Balsm.Auth.Infrastructure.Handlers;

/// Apple checks shared by sign-in and connecting Apple to an account.
internal static class AppleIdentitySupport
{
    // The app gives Apple sha256(raw nonce) and sends us the raw value; Apple
    // echoes the hash in the token, binding the token to this request.
    public static bool NonceMatches(string? rawNonce, string? tokenNonce)
    {
        if (string.IsNullOrWhiteSpace(rawNonce) || tokenNonce is null) return false;
        var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawNonce))).ToLowerInvariant();
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(tokenNonce));
    }

    // Best effort: the token only serves revocation, so any failure here is
    // logged (user id only) and the caller carries on.
    public static async Task CaptureRefreshTokenAsync(
        AppleTokenClient appleTokens, AppleRefreshTokenCipher cipher, ILogger logger,
        UserIdentity identity, string? code, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            logger.LogInformation("Apple refresh token not requested for user {UserId}: no authorization code", identity.UserId);
            return;
        }
        if (!appleTokens.IsConfigured)
        {
            logger.LogWarning("Apple refresh token not requested for user {UserId}: Apple key not configured (Apple:TeamId/ClientId/KeyId/PrivateKey)", identity.UserId);
            return;
        }
        try
        {
            var refreshToken = await appleTokens.ExchangeCodeAsync(code, ct).ConfigureAwait(false);
            if (refreshToken is null)
            {
                logger.LogWarning("Apple refresh token not obtained for user {UserId}", identity.UserId);
                return;
            }
            identity.SetAppleRefreshToken(cipher.Encrypt(refreshToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Apple refresh token capture failed for user {UserId}: {ExceptionType}",
                identity.UserId, ex.GetType().Name);
        }
    }
}
