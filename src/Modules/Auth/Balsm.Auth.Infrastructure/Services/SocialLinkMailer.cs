using Balsm.Infrastructure.Auth;

namespace Balsm.Auth.Infrastructure.Services;

/// <summary>Emails for linking Apple/Google to an existing account at sign-in.
/// A seam so tests can read the code.</summary>
public interface ISocialLinkMailer
{
    /// <summary>Sends the 6-digit code that proves the account holder.</summary>
    Task<OtpDelivery> SendCodeAsync(string email, string code, string? language, CancellationToken ct);

    /// <summary>Tells the account that <paramref name="provider"/> was linked to it, from <paramref name="deviceLabel"/>.</summary>
    Task SendLinkedNoticeAsync(string email, string provider, string? language, string? deviceLabel, CancellationToken ct);
}

/// <summary>
/// Sends the code-only <see cref="OtpEmailKind.LinkProvider"/> email and the
/// <see cref="ProviderLinkedEmail"/> heads-up through the same Resend sender as
/// every other code. Never logs the code or the address.
/// </summary>
public sealed class SocialLinkMailer(OtpService otpService) : ISocialLinkMailer
{
    public Task<OtpDelivery> SendCodeAsync(string email, string code, string? language, CancellationToken ct) =>
        otpService.SendAsync(email, code, string.Empty, language ?? "en", OtpEmailKind.LinkProvider, ct);

    public Task SendLinkedNoticeAsync(string email, string provider, string? language, string? deviceLabel, CancellationToken ct) =>
        otpService.SendProviderLinkedAsync(email, provider, language, deviceLabel, ct);
}
