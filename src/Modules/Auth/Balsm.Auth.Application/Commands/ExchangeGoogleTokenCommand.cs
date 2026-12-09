using MediatR;

namespace Balsm.Auth.Application.Commands;

/// <param name="AllowNewAccounts">False while <c>SocialSignIn:Enabled</c> is off: an existing
/// identity still signs in, an unknown subject gets <see cref="SocialSignInUnavailableException"/>.</param>
/// <param name="Language">The app's language; picks the language of the email sent when the
/// sign-in is linked to an existing account.</param>
/// <param name="TimeZone">The device's IANA time zone (e.g. <c>Africa/Cairo</c>); the time in that email.</param>
public sealed record ExchangeGoogleTokenCommand(
    string IdToken, Guid DeviceId, string DeviceLabel, string CountryCode,
    bool AllowNewAccounts = true, string? Language = null, string? TimeZone = null) : IRequest<AuthTokenResult>;
