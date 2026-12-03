using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Auth.Infrastructure.Handlers;
using Balsm.Infrastructure.Auth;
using Balsm.SharedKernel.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Balsm.Auth.Infrastructure.Services;

/// <summary>
/// Auth-side re-authentication check, reusing the sign-in validators: a password
/// for an email identity that has one, or a fresh Apple (nonce-bound) / Google
/// ID token whose <c>sub</c> is one of the account's own identities. Nothing
/// from the proof is logged.
/// </summary>
public sealed class AccountReauthenticator(
    AuthDbContext db,
    PasswordHasher hasher,
    AppleOidcValidator apple,
    GoogleOidcValidator google) : IAccountReauthenticator
{
    private const string AppleProvider = "apple";
    private const string GoogleProvider = "google";

    public async Task<ReauthOutcome> VerifyAsync(Guid userId, ReauthProof? proof, CancellationToken ct = default)
    {
        var identities = await db.UserIdentities.AsNoTracking()
            .Where(i => i.UserId == userId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // An email identity without a password signs in by emailed code only, so
        // there is nothing it could re-enter here; such an account (like a
        // device-only one) is exempt rather than locked out of deletion.
        var canReauthenticate = identities.Any(i =>
            (i.Provider == UserIdentity.EmailProvider && i.HasPassword) ||
            i.Provider is AppleProvider or GoogleProvider);
        if (!canReauthenticate) return ReauthOutcome.NotRequired;

        if (proof is null || string.IsNullOrWhiteSpace(proof.Method)) return ReauthOutcome.Required;

        var verified = proof.Method.Trim().ToLowerInvariant() switch
        {
            "password" => VerifyPassword(identities, proof.Password),
            AppleProvider => await VerifyAppleAsync(identities, proof, ct).ConfigureAwait(false),
            GoogleProvider => await VerifyGoogleAsync(identities, proof.IdToken, ct).ConfigureAwait(false),
            _ => false,
        };
        return verified ? ReauthOutcome.Verified : ReauthOutcome.Failed;
    }

    private bool VerifyPassword(List<UserIdentity> identities, string? password)
    {
        if (string.IsNullOrEmpty(password)) return false;
        return identities.Any(i => i.Provider == UserIdentity.EmailProvider && i.HasPassword &&
                                   hasher.Verify(password, i.PasswordHash!));
    }

    private async Task<bool> VerifyAppleAsync(List<UserIdentity> identities, ReauthProof proof, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(proof.IdToken) || !HasProvider(identities, AppleProvider)) return false;
        var payload = await apple.ValidateAsync(proof.IdToken, ct).ConfigureAwait(false);
        return payload is not null &&
               AppleIdentitySupport.NonceMatches(proof.Nonce, payload.Nonce) &&
               OwnsSubject(identities, AppleProvider, payload.Subject);
    }

    private async Task<bool> VerifyGoogleAsync(List<UserIdentity> identities, string? idToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idToken) || !HasProvider(identities, GoogleProvider)) return false;
        var payload = await google.ValidateAsync(idToken, ct).ConfigureAwait(false);
        return payload is not null && OwnsSubject(identities, GoogleProvider, payload.Subject);
    }

    private static bool HasProvider(List<UserIdentity> identities, string provider) =>
        identities.Any(i => i.Provider == provider);

    private static bool OwnsSubject(List<UserIdentity> identities, string provider, string subject) =>
        identities.Any(i => i.Provider == provider && string.Equals(i.ProviderSubject, subject, StringComparison.Ordinal));
}
