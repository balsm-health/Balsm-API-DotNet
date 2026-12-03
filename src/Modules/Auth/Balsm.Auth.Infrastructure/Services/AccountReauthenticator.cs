using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Auth.Infrastructure.Handlers;
using Balsm.Infrastructure.Auth;
using Balsm.SharedKernel.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Balsm.Auth.Infrastructure.Services;

/// <summary>
/// Auth-side re-authentication check, reusing the sign-in validators: a password
/// for an email identity that has one, a fresh Apple (nonce-bound) / Google ID
/// token whose <c>sub</c> is one of the account's own identities, or a
/// single-use code emailed to the address on file (the email identity, else an
/// Apple/Google email snapshot). Only a device-only account is exempt. Nothing
/// from the proof, the code or the address is logged.
/// </summary>
public sealed class AccountReauthenticator(
    AuthDbContext db,
    PasswordHasher hasher,
    AppleOidcValidator apple,
    GoogleOidcValidator google,
    OtpService otpService,
    DevOtpCodePolicy devCode,
    IReauthCodeMailer mailer) : IAccountReauthenticator
{
    private const string AppleProvider = "apple";
    private const string GoogleProvider = "google";

    /// What <c>POST /account/deletion/reauth-code</c> reports: codes live ten minutes.
    private const int CodeLifetimeSeconds = 600;

    public async Task<ReauthOutcome> VerifyAsync(Guid userId, ReauthProof? proof, CancellationToken ct = default)
    {
        var identities = await IdentitiesAsync(userId, ct).ConfigureAwait(false);
        if (MethodsOf(identities).Count == 0) return ReauthOutcome.NotRequired;

        if (proof is null || string.IsNullOrWhiteSpace(proof.Method)) return ReauthOutcome.Required;

        var verified = proof.Method.Trim().ToLowerInvariant() switch
        {
            ReauthMethods.Password => VerifyPassword(identities, proof.Password),
            ReauthMethods.Apple => await VerifyAppleAsync(identities, proof, ct).ConfigureAwait(false),
            ReauthMethods.Google => await VerifyGoogleAsync(identities, proof.IdToken, ct).ConfigureAwait(false),
            ReauthMethods.EmailCode => await VerifyEmailCodeAsync(userId, identities, proof.Code, ct).ConfigureAwait(false),
            _ => false,
        };
        return verified ? ReauthOutcome.Verified : ReauthOutcome.Failed;
    }

    public async Task<IReadOnlyList<string>> GetMethodsAsync(Guid userId, CancellationToken ct = default) =>
        MethodsOf(await IdentitiesAsync(userId, ct).ConfigureAwait(false));

    public async Task<ReauthCodeDelivery?> SendEmailCodeAsync(Guid userId, string? language, CancellationToken ct = default)
    {
        if (await AccountEmailLookup.FindAsync(db, userId, ct).ConfigureAwait(false) is not { } email) return null;

        // Only the newest code works: earlier ones are spent before it is stored.
        var (code, hash, _, _, expiresAt) = otpService.Generate();
        var prior = await db.ReauthChallenges
            .Where(c => c.UserId == userId && c.ConsumedAt == null)
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var challenge in prior) challenge.Consume();
        db.ReauthChallenges.Add(ReauthChallenge.Create(userId, hash, expiresAt));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        await mailer.SendAsync(email, code, language, ct).ConfigureAwait(false);
        return new ReauthCodeDelivery(email, CodeLifetimeSeconds);
    }

    private Task<List<UserIdentity>> IdentitiesAsync(Guid userId, CancellationToken ct) =>
        db.UserIdentities.AsNoTracking().Where(i => i.UserId == userId).ToListAsync(ct);

    /// In wire order: password, apple, google, email_code.
    private static List<string> MethodsOf(List<UserIdentity> identities)
    {
        var methods = new List<string>(4);
        if (identities.Any(i => i.Provider == UserIdentity.EmailProvider && i.HasPassword)) methods.Add(ReauthMethods.Password);
        if (HasProvider(identities, AppleProvider)) methods.Add(ReauthMethods.Apple);
        if (HasProvider(identities, GoogleProvider)) methods.Add(ReauthMethods.Google);
        if (EmailOnFile(identities) is not null) methods.Add(ReauthMethods.EmailCode);
        return methods;
    }

    /// The same address <see cref="AccountEmailLookup"/> picks.
    private static string? EmailOnFile(List<UserIdentity> identities) =>
        identities.Where(i => !string.IsNullOrEmpty(i.EmailNormalized))
            .OrderBy(i => i.Provider == UserIdentity.EmailProvider ? 0 : 1)
            .Select(i => i.EmailNormalized)
            .FirstOrDefault();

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

    /// Redeems the account's newest live code. A try is taken in the database
    /// before comparing, so parallel guesses cannot share one; a match spends
    /// the code. Failures also count towards the caller's re-auth limit.
    private async Task<bool> VerifyEmailCodeAsync(
        Guid userId, List<UserIdentity> identities, string? code, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code) || EmailOnFile(identities) is not { } email) return false;

        var challenge = await db.ReauthChallenges
            .Where(c => c.UserId == userId && c.ConsumedAt == null)
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (challenge is null || !challenge.IsRedeemable) return false;

        var tookATry = await db.ReauthChallenges
            .Where(c => c.Id == challenge.Id && c.ConsumedAt == null && c.Attempts < ReauthChallenge.MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Attempts, c => c.Attempts + 1), ct)
            .ConfigureAwait(false) == 1;
        if (!tookATry) return false;

        var trimmed = code.Trim();
        if (!otpService.Verify(trimmed, challenge.CodeHash) && !devCode.Accepts(email, trimmed)) return false;

        // Spent only if still unspent: two requests with one code cannot both pass.
        var now = DateTime.UtcNow;
        return await db.ReauthChallenges
            .Where(c => c.Id == challenge.Id && c.ConsumedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ConsumedAt, now), ct)
            .ConfigureAwait(false) == 1;
    }

    private static bool HasProvider(List<UserIdentity> identities, string provider) =>
        identities.Any(i => i.Provider == provider);

    private static bool OwnsSubject(List<UserIdentity> identities, string provider, string subject) =>
        identities.Any(i => i.Provider == provider && string.Equals(i.ProviderSubject, subject, StringComparison.Ordinal));
}
