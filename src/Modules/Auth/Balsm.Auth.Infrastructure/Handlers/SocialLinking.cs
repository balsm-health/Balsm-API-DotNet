using Balsm.Auth.Domain;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.SharedKernel.Results;
using Microsoft.EntityFrameworkCore;

namespace Balsm.Auth.Infrastructure.Handlers;

/// <summary>Adds an Apple/Google identity to an existing account at sign-in.</summary>
internal static class SocialLinking
{
    /// <summary>
    /// Adds <paramref name="signIn"/>'s identity to <paramref name="targetId"/>, under
    /// the account's identity lock so two links cannot both pass the
    /// one-per-provider check, and saves it with whatever <paramref name="alongside"/>
    /// changes. Nothing is saved on failure: <c>ProviderAlreadyLinked</c> when the
    /// account has another account of that provider, <c>IdentityInUse</c> when the
    /// provider account is already connected elsewhere.
    /// </summary>
    public static Task<Result> AddIdentityAsync(
        AuthDbContext authDb, Guid targetId, SocialSignUpRequest signIn, Action? alongside, CancellationToken ct) =>
        authDb.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await authDb.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var identities = await IdentityStore.LockIdentitiesAsync(authDb, targetId, ct).ConfigureAwait(false);
            if (identities.Any(i => i.Provider == signIn.Provider)) return Result.Failure(AuthErrors.ProviderAlreadyLinked);
            if (await authDb.UserIdentities.AnyAsync(
                    i => i.Provider == signIn.Provider && i.ProviderSubject == signIn.Subject, ct).ConfigureAwait(false))
                return Result.Failure(AuthErrors.IdentityInUse);

            var now = DateTime.UtcNow;
            var identity = UserIdentity.Create(targetId, signIn.Provider, signIn.Subject, signIn.Email);
            if (signIn.EmailVerified && signIn.Email is not null) identity.ConfirmEmail(now);
            if (signIn.Provider == "apple")
            {
                identity.MarkAppleConsent(now);
                if (signIn.AppleRefreshTokenCiphertext is not null) identity.SetAppleRefreshToken(signIn.AppleRefreshTokenCiphertext);
            }
            authDb.UserIdentities.Add(identity);
            alongside?.Invoke();
            await authDb.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return Result.Success();
        });
}
