using Balsm.Auth.Application.Commands;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Auth.Infrastructure.Handlers;
using Balsm.Auth.Infrastructure.Services;
using Balsm.Infrastructure.Audit;
using Balsm.Infrastructure.Auth;
using Balsm.SharedKernel.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Balsm.Auth.Tests;

/// <summary>Completes a held-back first sign-in the way the person can.</summary>
internal static class SocialLinkTestSupport
{
    public static readonly Guid DeviceId = Guid.Parse("00000000-0000-0000-0000-0000000000d1");

    public static SocialLinkHandler LinkHandler(
        AuthDbContext db, IUserAccountProvisioner provisioner, IConfiguration config, ISocialLinkMailer? mailer = null) =>
        new(db, provisioner, new OtpService(config, NullLogger<OtpService>.Instance),
            mailer ?? new CapturingLinkMailer(), new JwtService(config), new RecordingAppleRevoker(),
            new RecordingAuditLogWriter(), NullLogger<SocialLinkHandler>.Instance);

    /// <summary>The sign-in's result, or, when it was held back, the result of
    /// choosing a separate account: what a first sign-in did before linking existed.</summary>
    public static async Task<AuthTokenResult> OrSeparateAsync(
        Task<AuthTokenResult> signIn, AuthDbContext db, IUserAccountProvisioner provisioner, IConfiguration config)
    {
        try
        {
            return await signIn;
        }
        catch (AccountLinkRequiredException ex)
        {
            var separate = await LinkHandler(db, provisioner, config)
                .Handle(new CreateSeparateSocialAccountCommand(ex.Offer.Ticket, DeviceId, "test"), CancellationToken.None);
            return separate.Value!;
        }
    }
}

/// <summary>Keeps the codes and notices instead of emailing them.</summary>
internal sealed class CapturingLinkMailer : ISocialLinkMailer
{
    public List<(string Email, string Code)> Codes { get; } = [];
    public List<(string Email, string Provider)> Notices { get; } = [];

    public Task<OtpDelivery> SendCodeAsync(string email, string code, string provider, string? language, CancellationToken ct)
    {
        Codes.Add((email, code));
        return Task.FromResult(OtpDelivery.Sent);
    }

    public Task SendLinkedNoticeAsync(string email, string provider, string? language, string? deviceLabel, bool replaced, CancellationToken ct, string? timeZone = null)
    {
        Notices.Add((email, provider));
        return Task.CompletedTask;
    }
}

/// <summary>Records which accounts had their Apple grant revoked.</summary>
internal sealed class RecordingAppleRevoker : IAppleGrantRevoker
{
    public List<Guid> Revoked { get; } = [];

    public Task<string> RevokeForAccountAsync(Guid userId, CancellationToken ct = default)
    {
        Revoked.Add(userId);
        return Task.FromResult("revoked");
    }
}

/// <summary>Keeps audit rows instead of writing them to the platform database.</summary>
internal sealed class RecordingAuditLogWriter : IAuditLogWriter
{
    public List<AuditLog> Rows { get; } = [];

    public Task WriteAsync(AuditLog row, CancellationToken ct = default)
    {
        Rows.Add(row);
        return Task.CompletedTask;
    }
}
