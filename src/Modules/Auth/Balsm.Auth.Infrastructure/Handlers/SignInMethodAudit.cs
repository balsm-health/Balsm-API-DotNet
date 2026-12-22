using System.Text.Json;
using Balsm.Infrastructure.Audit;
using Microsoft.Extensions.Logging;

namespace Balsm.Auth.Infrastructure.Handlers;

/// <summary>
/// Audit-log entries (the platform <see cref="IAuditLogWriter"/>, read back by
/// <c>GET /audit</c>) for changes to how an account signs in. An entry names the
/// account, the action, the provider and the outcome, with the request's
/// correlation id; never an email, a name, a code, a ticket or a provider subject.
/// </summary>
internal static class SignInMethodAudit
{
    public const string Module = "Auth";

    /// <summary>Apple/Google linked at sign-in without a code: the verified address is Google-managed or at a consumer mailbox provider.</summary>
    public const string AutoLinked = "SocialLink.AutoLinked";

    /// <summary>Apple/Google linked to an existing account with the emailed code.</summary>
    public const string LinkedByCode = "SocialLink.LinkedByCode";

    /// <summary>As <see cref="LinkedByCode"/>, and the account's previous account of that provider was removed.</summary>
    public const string ProviderReplaced = "SocialLink.ProviderReplaced";

    /// <summary>A held-back sign-in became a new, separate account.</summary>
    public const string SeparateAccountCreated = "SocialLink.SeparateAccountCreated";

    /// <summary>Linking to the account paused after too many wrong codes.</summary>
    public const string LinkPaused = "SocialLink.Paused";

    /// <summary>The signed-in user connected Apple/Google from settings.</summary>
    public const string IdentityConnected = "Identity.Connected";

    /// <summary>The signed-in user disconnected a sign-in method.</summary>
    public const string IdentityDisconnected = "Identity.Disconnected";

    public const string Succeeded = "success";
    public const string Denied = "denied";

    /// <summary>
    /// Writes the entry. Best effort: it runs after the change committed, so a
    /// failed write is logged (without details) rather than undoing the sign-in.
    /// </summary>
    public static async Task RecordAsync(
        IAuditLogWriter writer, ILogger logger, Guid userId, string action, string provider, string outcome,
        CancellationToken ct)
    {
        var context = AuditContext.Current;
        var now = DateTime.UtcNow;
        try
        {
            await writer.WriteAsync(new AuditLog
            {
                OccurredAt = now,
                CreatedAt = now,
                Actor = context?.Actor ?? userId.ToString(),
                SourceIp = context?.SourceIp,
                CorrelationId = context?.CorrelationId,
                Module = Module,
                Action = action,
                TargetType = "User",
                TargetId = userId.ToString(),
                DetailsJson = JsonSerializer.Serialize(new { provider, outcome }),
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Audit entry {Action} for user {UserId} not written: {ExceptionType}",
                action, userId, ex.GetType().Name);
        }
    }
}
