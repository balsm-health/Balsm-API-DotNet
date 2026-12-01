using Balsm.SharedKernel.Results;
using MediatR;

namespace Balsm.Auth.Application.Commands;

/// <summary>One way the user can sign in: the email identity, Apple or Google.</summary>
/// <param name="Provider"><c>email</c>, <c>apple</c> or <c>google</c>.</param>
/// <param name="Email">The address on the identity, if the provider shared one.</param>
/// <param name="LinkedAt">When the identity was created (UTC).</param>
/// <param name="CanDisconnect">False for the email identity and for the last sign-in method.</param>
public sealed record AccountIdentityDto(string Provider, string? Email, DateTime LinkedAt, bool CanDisconnect);

/// <summary>Lists the signed-in user's sign-in methods.</summary>
public sealed record ListAccountIdentitiesQuery(Guid UserId) : IRequest<IReadOnlyList<AccountIdentityDto>>;

/// <summary>Connects a Google account (by its <c>sub</c>) to the signed-in user.
/// Throws <see cref="SocialSignInUnavailableException"/> when Google is not configured and
/// <see cref="UnauthorizedAccessException"/> for an invalid ID token.</summary>
public sealed record LinkGoogleIdentityCommand(Guid UserId, string IdToken)
    : IRequest<Result<IReadOnlyList<AccountIdentityDto>>>;

/// <summary>Connects an Apple account (by its <c>sub</c>) to the signed-in user.</summary>
/// <param name="AuthorizationCode">Apple's one-time code; exchanged for a refresh token kept for revocation.</param>
/// <param name="Nonce">The raw nonce; its SHA-256 hex must equal the ID token's <c>nonce</c> claim.</param>
public sealed record LinkAppleIdentityCommand(Guid UserId, string IdToken, string? AuthorizationCode, string? Nonce)
    : IRequest<Result<IReadOnlyList<AccountIdentityDto>>>;

/// <summary>Disconnects the user's Apple or Google identity. Apple's grant is
/// revoked (best effort) before the identity is removed.</summary>
public sealed record UnlinkIdentityCommand(Guid UserId, string Provider)
    : IRequest<Result<IReadOnlyList<AccountIdentityDto>>>;
