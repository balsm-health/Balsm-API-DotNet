using Balsm.SharedKernel.Results;
using MediatR;

namespace Balsm.Auth.Application.Commands;

/// <summary>One way the user can sign in: the email identity, Apple or Google.</summary>
/// <param name="Provider"><c>email</c>, <c>apple</c> or <c>google</c>.</param>
/// <param name="Email">The address on the identity, if the provider shared one.</param>
/// <param name="LinkedAt">When the identity was created (UTC).</param>
/// <param name="CanDisconnect">False only for the last sign-in method.</param>
/// <param name="HasPassword">True only for the email identity when a password is set; always false for Apple and Google. Never carries the password itself.</param>
public sealed record AccountIdentityDto(string Provider, string? Email, DateTime LinkedAt, bool CanDisconnect, bool HasPassword);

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

/// <summary>Disconnects the user's email, Apple or Google identity. Apple's grant is
/// revoked (best effort) after the identity is removed.</summary>
public sealed record UnlinkIdentityCommand(Guid UserId, string Provider)
    : IRequest<Result<IReadOnlyList<AccountIdentityDto>>>;

/// <summary>Step one of adding email + password: emails a code to <paramref name="Email"/>.
/// Fails with <c>EmailInUse</c> when the mailbox signs in to another account,
/// <c>ProviderAlreadyLinked</c> when the user already has an email identity,
/// <c>InvalidEmail</c> for a malformed address. Throws <see cref="OtpRateLimitException"/>
/// over the code budget and <see cref="AccountLockedException"/> while the mailbox is locked.</summary>
/// <param name="ClientIp">Caller IP, for the per-IP code budget.</param>
/// <param name="Language">The app's language; picks the email's language.</param>
/// <returns>Seconds until the code expires.</returns>
public sealed record StartEmailIdentityCommand(Guid UserId, string Email, string? ClientIp = null, string? Language = null)
    : IRequest<Result<int>>;

/// <summary>Step two: redeems the emailed code and adds the email identity, with
/// <paramref name="Password"/>, to the signed-in account. Fails with
/// <c>WeakPassword</c>, <c>InvalidCode</c>, <c>EmailInUse</c> or
/// <c>ProviderAlreadyLinked</c>; throws <see cref="AccountLockedException"/> after too many wrong codes.</summary>
public sealed record CompleteEmailIdentityCommand(Guid UserId, string Email, string Code, string Password)
    : IRequest<Result<IReadOnlyList<AccountIdentityDto>>>;
