using Balsm.Infrastructure.Auth;

namespace Balsm.Auth.Infrastructure.Services;

/// <summary>Delivers a re-authentication code. A seam so tests can read the code.</summary>
public interface IReauthCodeMailer
{
    Task SendAsync(string email, string code, string? language, CancellationToken ct);
}

/// <summary>
/// Sends the code-only "confirm it's you" deletion email (English or Arabic by
/// <paramref name="language"/>) through the same Resend sender and layout as
/// every other code. Never logs the code or the address.
/// </summary>
public sealed class ReauthCodeMailer(OtpService otpService) : IReauthCodeMailer
{
    public Task SendAsync(string email, string code, string? language, CancellationToken ct) =>
        otpService.SendAsync(email, code, string.Empty, language ?? "en", OtpEmailKind.DeletionReauth, ct);
}
