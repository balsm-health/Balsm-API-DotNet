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

    /// Stores the refresh token Apple issues for <paramref name="code"/> and returns
    /// the (unvalidated) ID token that came with it, or null when there is none.
    /// Best effort: the token only serves revocation, so any failure here is
    /// logged (user id only) and the caller carries on.
    public static async Task<string?> CaptureRefreshTokenAsync(
        AppleTokenClient appleTokens, AppleRefreshTokenCipher cipher, ILogger logger,
        UserIdentity identity, string? code, CancellationToken ct)
    {
        var (ciphertext, idToken) = await ExchangeCodeAsync(appleTokens, cipher, logger, identity.UserId, code, ct)
            .ConfigureAwait(false);
        if (ciphertext is not null) identity.SetAppleRefreshToken(ciphertext);
        return idToken;
    }

    /// Exchanges <paramref name="code"/> for Apple's refresh token, encrypted, and
    /// the (unvalidated) ID token that came with it; nulls when there is none.
    /// <paramref name="userId"/> is for the log only (empty before an account exists).
    /// Best effort, like <see cref="CaptureRefreshTokenAsync"/>.
    public static async Task<(byte[]? Ciphertext, string? IdToken)> ExchangeCodeAsync(
        AppleTokenClient appleTokens, AppleRefreshTokenCipher cipher, ILogger logger,
        Guid userId, string? code, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            logger.LogInformation("Apple refresh token not requested for user {UserId}: no authorization code", userId);
            return (null, null);
        }
        if (!appleTokens.IsConfigured)
        {
            logger.LogWarning("Apple refresh token not requested for user {UserId}: Apple key not configured (Apple:TeamId/ClientId/KeyId/PrivateKey)", userId);
            return (null, null);
        }
        try
        {
            var exchange = await appleTokens.ExchangeCodeAsync(code, ct).ConfigureAwait(false);
            if (exchange is null)
            {
                logger.LogWarning("Apple refresh token not obtained for user {UserId}", userId);
                return (null, null);
            }
            return (cipher.Encrypt(exchange.RefreshToken), exchange.IdToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Apple refresh token capture failed for user {UserId}: {ExceptionType}",
                userId, ex.GetType().Name);
            return (null, null);
        }
    }
}
