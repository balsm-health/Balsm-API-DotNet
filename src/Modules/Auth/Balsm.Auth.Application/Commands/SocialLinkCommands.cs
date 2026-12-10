using Balsm.SharedKernel.Results;
using MediatR;

namespace Balsm.Auth.Application.Commands;

/// <summary>Why a first Apple/Google sign-in was held back.</summary>
public static class AccountLinkReasons
{
    /// <summary>The provider vouched for an email that already signs in to a Balsm account.</summary>
    public const string EmailMatch = "email_match";

    /// <summary>Apple hid the address (Hide My Email) or sent none, so the app asks
    /// whether the person already has an account.</summary>
    public const string HiddenEmail = "hidden_email";
}

/// <summary>
/// What the app needs to offer "link to your account or create a separate one".
/// For <see cref="AccountLinkReasons.EmailMatch"/> it describes the existing
/// account, which the person already proved with the provider: its email, when
/// it was created and how it signs in. Never a name or any health data. For
/// <see cref="AccountLinkReasons.HiddenEmail"/> only the ticket and provider are set.
/// </summary>
/// <param name="Ticket">Opaque token for the link endpoints; valid <paramref name="ExpiresInSeconds"/>.</param>
/// <param name="Reason">An <see cref="AccountLinkReasons"/> value.</param>
/// <param name="Provider"><c>google</c> or <c>apple</c>.</param>
/// <param name="Email">The existing account's email sign-in address.</param>
/// <param name="AccountSince">The month the existing account was created, <c>yyyy-MM</c>.</param>
/// <param name="SignInMethods">How the existing account signs in today (<c>email</c>, <c>apple</c>, <c>google</c>).</param>
/// <param name="HasPassword">True when the existing account's email sign-in has a password.</param>
/// <param name="ProviderAlreadyLinked">True when the existing account already has a different account of this provider; linking replaces it.</param>
/// <param name="LinkedProviderEmail">That other provider account's address, masked (<c>la•••8@gmail.com</c>).</param>
/// <param name="ExpiresInSeconds">Seconds left to choose.</param>
public sealed record AccountLinkOffer(
    string Ticket,
    string Reason,
    string Provider,
    string? Email,
    string? AccountSince,
    IReadOnlyList<string> SignInMethods,
    bool HasPassword,
    bool ProviderAlreadyLinked,
    string? LinkedProviderEmail,
    int ExpiresInSeconds);

/// <summary>
/// A first Apple/Google sign-in that may belong to an existing account. Nothing
/// was created or linked; the API answers 409 <c>AccountLinkRequired</c> with
/// <see cref="Offer"/>.
/// </summary>
public sealed class AccountLinkRequiredException(AccountLinkOffer offer)
    : Exception("Sign-in held back: the person chooses to link or create a separate account")
{
    public AccountLinkOffer Offer { get; } = offer;
}

/// <summary>
/// Emails a 6-digit code to the existing account. For a hidden-email ticket,
/// <paramref name="Email"/> is the address the person says their account uses;
/// when no account uses it nothing is sent, and the answer is the same, so the
/// endpoint cannot tell anyone which addresses have accounts.
/// Fails with <c>LinkExpired</c> or <c>InvalidEmail</c>; throws
/// <see cref="OtpRateLimitException"/> inside the resend gap or over the
/// ticket's sends, and <see cref="AccountLockedException"/> while linking to that account is paused.
/// </summary>
/// <returns>Seconds until the code (the ticket) expires.</returns>
public sealed record SendSocialLinkCodeCommand(string Ticket, string? Email, string? Language)
    : IRequest<Result<int>>;

/// <summary>
/// Redeems the emailed code: connects the Apple/Google account to the existing
/// account (replacing a different one of the same provider), signs in to it, and
/// emails that account a heads-up. Fails with <c>LinkExpired</c> or
/// <c>IdentityInUse</c>; throws <see cref="SocialLinkCodeRejected"/> for a wrong code and
/// <see cref="AccountLockedException"/> on the last wrong try and while paused.
/// </summary>
/// <param name="TimeZone">The device's IANA time zone; the time in the heads-up email.</param>
public sealed record VerifySocialLinkCommand(string Ticket, string Code, Guid DeviceId, string DeviceLabel, string? TimeZone = null)
    : IRequest<Result<AuthTokenResult>>;

/// <summary>A wrong code, with the tries the ticket has left.</summary>
public sealed class SocialLinkCodeRejected(int attemptsLeft) : Exception("The code is wrong or has expired")
{
    public int AttemptsLeft { get; } = attemptsLeft;
}

/// <summary>
/// The person chose a separate account: creates it from the held-back sign-in,
/// exactly as a first sign-in with an unknown email would, and signs in.
/// Fails with <c>LinkExpired</c> or <c>IdentityInUse</c>; throws
/// <see cref="SocialSignInUnavailableException"/> while <c>SocialSignIn:Enabled</c> is off.
/// </summary>
public sealed record CreateSeparateSocialAccountCommand(
    string Ticket, Guid DeviceId, string DeviceLabel, bool AllowNewAccounts = true)
    : IRequest<Result<AuthTokenResult>>;
