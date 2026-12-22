using MediatR;

namespace Balsm.Auth.Application.Commands;

/// <param name="AuthorizationCode">Apple's one-time code; exchanged for a refresh token kept for revocation.</param>
/// <param name="Nonce">The raw nonce; its SHA-256 hex must equal the ID token's <c>nonce</c> claim.</param>
/// <param name="AllowNewAccounts">False while <c>SocialSignIn:Enabled</c> is off: an existing
/// identity still signs in, an unknown subject gets <see cref="SocialSignInUnavailableException"/>.</param>
/// <param name="GivenName">The given name Apple handed the app (first authorization only). Saved
/// to the profile when this sign-in creates the account; ignored otherwise.</param>
/// <param name="FamilyName">The family name, likewise.</param>
/// <param name="Language">The app's language; picks the language of the email sent when the
/// sign-in is linked to an existing account.</param>
/// <param name="TimeZone">The device's IANA time zone (e.g. <c>Africa/Cairo</c>); the time in that email.</param>
/// <param name="AutoLinkVerifiedConsumerEmail"><c>SocialSignIn:AutoLinkVerifiedConsumerEmail</c>: when true a first
/// sign-in whose verified, shared (not Hide My Email) consumer-provider address already has an account is linked to
/// it at once; when false that match is offered (<see cref="AccountLinkRequiredException"/>) and linking takes the
/// emailed code.</param>
public sealed record ExchangeAppleTokenCommand(
    string IdToken, Guid DeviceId, string DeviceLabel, string CountryCode,
    string? AuthorizationCode, string? Nonce, bool AllowNewAccounts = true,
    string? GivenName = null, string? FamilyName = null, string? Language = null, string? TimeZone = null,
    bool AutoLinkVerifiedConsumerEmail = true) : IRequest<AuthTokenResult>;
