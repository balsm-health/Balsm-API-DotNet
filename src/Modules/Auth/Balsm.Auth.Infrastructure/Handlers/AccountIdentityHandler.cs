using Balsm.Auth.Application.Commands;
using Balsm.Auth.Domain;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Infrastructure.Auth;
using Balsm.Infrastructure.Encryption;
using Balsm.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Balsm.Auth.Infrastructure.Handlers;

/// <summary>
/// The signed-in user's sign-in methods: list, connect Apple/Google, disconnect.
/// Identities link by provider <c>sub</c> only, never by email, and an identity
/// owned by another account is refused rather than merged.
/// </summary>
public sealed class AccountIdentityHandler(
    AuthDbContext authDb,
    GoogleOidcValidator googleOidc,
    AppleOidcValidator appleOidc,
    AppleTokenClient appleTokens,
    AppleRefreshTokenCipher cipher,
    ILogger<AccountIdentityHandler> logger) :
    IRequestHandler<ListAccountIdentitiesQuery, IReadOnlyList<AccountIdentityDto>>,
    IRequestHandler<LinkGoogleIdentityCommand, Result<IReadOnlyList<AccountIdentityDto>>>,
    IRequestHandler<LinkAppleIdentityCommand, Result<IReadOnlyList<AccountIdentityDto>>>,
    IRequestHandler<UnlinkIdentityCommand, Result<IReadOnlyList<AccountIdentityDto>>>
{
    private const string Google = "google";
    private const string Apple = "apple";

    public Task<IReadOnlyList<AccountIdentityDto>> Handle(ListAccountIdentitiesQuery query, CancellationToken ct) =>
        ListAsync(query.UserId, ct);

    public async Task<Result<IReadOnlyList<AccountIdentityDto>>> Handle(LinkGoogleIdentityCommand cmd, CancellationToken ct)
    {
        if (!googleOidc.IsConfigured) throw new SocialSignInUnavailableException();
        var payload = await googleOidc.ValidateAsync(cmd.IdToken, ct).ConfigureAwait(false)
            ?? throw new UnauthorizedAccessException("Google ID token validation failed");

        var linked = await FindOrCreateAsync(cmd.UserId, Google, payload.Subject, payload.Email, payload.EmailVerified, ct)
            .ConfigureAwait(false);
        if (linked.IsFailure) return Fail(linked.Error!);

        await authDb.SaveChangesAsync(ct).ConfigureAwait(false);
        return Result.Success(await ListAsync(cmd.UserId, ct).ConfigureAwait(false));
    }

    public async Task<Result<IReadOnlyList<AccountIdentityDto>>> Handle(LinkAppleIdentityCommand cmd, CancellationToken ct)
    {
        if (!appleOidc.IsConfigured) throw new SocialSignInUnavailableException();
        var payload = await appleOidc.ValidateAsync(cmd.IdToken, ct).ConfigureAwait(false)
            ?? throw new UnauthorizedAccessException("Apple ID token validation failed");
        if (!AppleIdentitySupport.NonceMatches(cmd.Nonce, payload.Nonce))
            throw new UnauthorizedAccessException("Apple ID token nonce mismatch");

        var linked = await FindOrCreateAsync(cmd.UserId, Apple, payload.Subject, payload.Email, payload.EmailVerified, ct)
            .ConfigureAwait(false);
        if (linked.IsFailure) return Fail(linked.Error!);

        var identity = linked.Value!;
        identity.MarkAppleConsent(DateTime.UtcNow);
        await AppleIdentitySupport.CaptureRefreshTokenAsync(appleTokens, cipher, logger, identity, cmd.AuthorizationCode, ct)
            .ConfigureAwait(false);

        await authDb.SaveChangesAsync(ct).ConfigureAwait(false);
        return Result.Success(await ListAsync(cmd.UserId, ct).ConfigureAwait(false));
    }

    public async Task<Result<IReadOnlyList<AccountIdentityDto>>> Handle(UnlinkIdentityCommand cmd, CancellationToken ct)
    {
        var provider = cmd.Provider.Trim().ToLowerInvariant();
        if (provider is not (Google or Apple)) return Fail(AuthErrors.IdentityNotLinked);

        var identities = await authDb.UserIdentities
            .Where(i => i.UserId == cmd.UserId)
            .ToListAsync(ct).ConfigureAwait(false);
        var identity = identities.FirstOrDefault(i => i.Provider == provider);
        if (identity is null) return Fail(AuthErrors.IdentityNotLinked);
        if (identities.Count == 1) return Fail(AuthErrors.LastSignInMethod);

        if (provider == Apple) await RevokeAppleGrantAsync(identity, ct).ConfigureAwait(false);
        authDb.UserIdentities.Remove(identity);
        await authDb.SaveChangesAsync(ct).ConfigureAwait(false);

        return Result.Success(await ListAsync(cmd.UserId, ct).ConfigureAwait(false));
    }

    /// The identity for <paramref name="subject"/>, created for the user when new;
    /// a failure when it belongs to someone else or the user has another one.
    private async Task<Result<UserIdentity>> FindOrCreateAsync(
        Guid userId, string provider, string subject, string? rawEmail, bool emailVerified, CancellationToken ct)
    {
        var email = string.IsNullOrWhiteSpace(rawEmail) ? null : rawEmail.Trim().ToLowerInvariant();
        var identity = await authDb.UserIdentities
            .FirstOrDefaultAsync(i => i.Provider == provider && i.ProviderSubject == subject, ct)
            .ConfigureAwait(false);

        if (identity is not null)
        {
            if (identity.UserId != userId) return Result.Failure<UserIdentity>(AuthErrors.IdentityInUse);
            identity.RefreshProviderEmail(email);
        }
        else
        {
            if (await authDb.UserIdentities.AnyAsync(i => i.UserId == userId && i.Provider == provider, ct)
                    .ConfigureAwait(false))
                return Result.Failure<UserIdentity>(AuthErrors.ProviderAlreadyLinked);
            identity = UserIdentity.Create(userId, provider, subject, email);
            authDb.UserIdentities.Add(identity);
        }

        if (emailVerified && email is not null && identity.EmailConfirmedAt is null)
            identity.ConfirmEmail(DateTime.UtcNow);
        return Result.Success(identity);
    }

    // Best effort: Apple being down must not keep the user connected. The
    // token goes either way; it is useless once the identity row is gone.
    private async Task RevokeAppleGrantAsync(UserIdentity identity, CancellationToken ct)
    {
        var blob = identity.AppleRefreshTokenCiphertext;
        identity.ClearAppleRefreshToken();
        if (blob is null || !appleTokens.IsConfigured) return;
        try
        {
            var outcome = await appleTokens.RevokeAsync(cipher.Decrypt(blob), ct).ConfigureAwait(false);
            if (outcome != AppleRevokeOutcome.Revoked)
                logger.LogWarning("Apple revoke on disconnect for user {UserId}: {Outcome}", identity.UserId, outcome);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Apple revoke on disconnect failed for user {UserId}: {ExceptionType}",
                identity.UserId, ex.GetType().Name);
        }
    }

    private static Result<IReadOnlyList<AccountIdentityDto>> Fail(Error error) =>
        Result.Failure<IReadOnlyList<AccountIdentityDto>>(error);

    private async Task<IReadOnlyList<AccountIdentityDto>> ListAsync(Guid userId, CancellationToken ct)
    {
        var identities = await authDb.UserIdentities.AsNoTracking()
            .Where(i => i.UserId == userId)
            .ToListAsync(ct).ConfigureAwait(false);
        var canDisconnectSocial = identities.Count > 1;
        return identities
            .OrderBy(i => i.Provider == UserIdentity.EmailProvider ? 0 : 1)
            .ThenBy(i => i.CreatedAt)
            .Select(i => new AccountIdentityDto(
                i.Provider,
                i.EmailNormalized,
                DateTime.SpecifyKind(i.CreatedAt, DateTimeKind.Utc),
                i.Provider != UserIdentity.EmailProvider && canDisconnectSocial))
            .ToList();
    }
}
