using MediatR;

namespace Balsm.Auth.Application.Commands;

/// <param name="AllowNewAccounts">False while <c>SocialSignIn:Enabled</c> is off: an existing
/// identity still signs in, an unknown subject gets <see cref="SocialSignInUnavailableException"/>.</param>
/// <param name="Language">The app's language; picks the language of the email sent when the
/// sign-in is linked to an existing account.</param>
/// <param name="TimeZone">The device's IANA time zone (e.g. <c>Africa/Cairo</c>); the time in that email.</param>
/// <param name="AutoLinkVerifiedConsumerEmail"><c>SocialSignIn:AutoLinkVerifiedConsumerEmail</c> (formerly
/// <c>AutoLinkGoogleManaged</c>): when true a first sign-in whose verified Gmail/Workspace or consumer-provider
/// address already has an account is linked to it at once; when false that match is offered
/// (<see cref="AccountLinkRequiredException"/>) and linking takes the emailed code, like any other address.</param>
public sealed record ExchangeGoogleTokenCommand(
    string IdToken, Guid DeviceId, string DeviceLabel, string CountryCode,
    bool AllowNewAccounts = true, string? Language = null, string? TimeZone = null,
    bool AutoLinkVerifiedConsumerEmail = true) : IRequest<AuthTokenResult>;
