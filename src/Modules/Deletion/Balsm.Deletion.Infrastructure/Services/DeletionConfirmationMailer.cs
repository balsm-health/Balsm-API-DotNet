using Balsm.Infrastructure.Auth;
using Balsm.Infrastructure.Configuration;
using Microsoft.Extensions.Configuration;
using Balsm.SharedKernel.Contracts;

namespace Balsm.Deletion.Infrastructure.Services;

/// <summary>Emails the deletion-confirmation link to the account's own address.</summary>
public interface IDeletionConfirmationMailer
{
    /// <summary>False when the account has no deliverable email address.</summary>
    /// <param name="language"><c>en</c> or <c>ar</c>.</param>
    Task<bool> SendAsync(Guid userId, string confirmUrl, string cancelUrl, string language, CancellationToken ct);
}

/// <summary>Resend-backed mailer, reusing the OTP email infrastructure.</summary>
public sealed class DeletionConfirmationMailer(IAccountEmailLookup emails, OtpService otp, IConfiguration configuration)
    : IDeletionConfirmationMailer
{
    public async Task<bool> SendAsync(Guid userId, string confirmUrl, string cancelUrl, string language, CancellationToken ct)
    {
        var email = await emails.GetEmailAsync(userId, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(email)) return false;
        await otp.SendDeletionConfirmationAsync(
            email, confirmUrl, cancelUrl, language, DeletionOptions.From(configuration).GracePeriod, ct).ConfigureAwait(false);
        return true;
    }
}
