using Balsm.Deletion.Application.Commands;
using Balsm.Deletion.Domain.Entities;
using Balsm.Deletion.Infrastructure.Data;
using Balsm.Deletion.Infrastructure.Services;
using Balsm.Infrastructure.RateLimit;
using Balsm.SharedKernel.Contracts;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Balsm.Deletion.Infrastructure.Handlers;

public sealed class GetDeletionStatusHandler(DeletionStatusReader reader)
    : IRequestHandler<GetDeletionStatusQuery, DeletionStatus>
{
    public Task<DeletionStatus> Handle(GetDeletionStatusQuery query, CancellationToken ct) =>
        reader.GetAsync(query.UserId, ct);
}

/// <summary>
/// Emails a fresh link for the pending request, in the language it was made in.
/// The previous token is dropped, so its link answers 410. At most
/// <see cref="MaxPerHour"/> per user per hour.
/// </summary>
public sealed class ResendDeletionConfirmationHandler(
    DeletionDbContext db,
    DeletionStatusReader reader,
    IDeletionConfirmationMailer mailer,
    IConfiguration configuration,
    IRateLimitStore rateLimits,
    TimeProvider time) : IRequestHandler<ResendDeletionConfirmationCommand, ResendDeletionResult>
{
    public const int MaxPerHour = 3;
    private static readonly TimeSpan Window = TimeSpan.FromHours(1);

    public async Task<ResendDeletionResult> Handle(ResendDeletionConfirmationCommand cmd, CancellationToken ct)
    {
        var status = await reader.GetAsync(cmd.UserId, ct);
        if (status.State != DeletionStates.AwaitingEmailConfirmation)
            return new ResendDeletionResult(ResendDeletionOutcome.NoPendingConfirmation);

        var decision = await rateLimits.TryConsumeAsync($"deletion-resend:user:{cmd.UserId}", MaxPerHour, Window, ct);
        if (!decision.Allowed)
            return new ResendDeletionResult(ResendDeletionOutcome.RateLimited, RetryAfterSeconds: decision.RetryAfterSeconds);

        var previous = await db.DeletionConfirmations
            .Where(c => c.UserId == cmd.UserId && c.UsedAt == null)
            .ToListAsync(ct);
        var language = previous.OrderByDescending(c => c.CreatedAt).Select(c => c.Language).FirstOrDefault() ?? "en";
        db.DeletionConfirmations.RemoveRange(previous);

        var now = time.GetUtcNow().UtcDateTime;
        var (confirmation, token) = DeletionConfirmation.Create(cmd.UserId, now, language);
        var links = DeletionLinks.For(configuration, token);
        if (!await mailer.SendAsync(cmd.UserId, links.Confirm, links.Cancel, language, ct))
        {
            // The address is gone: there is nothing left to confirm by email.
            await db.SaveChangesAsync(ct);
            return new ResendDeletionResult(ResendDeletionOutcome.NoPendingConfirmation);
        }

        db.DeletionConfirmations.Add(confirmation);
        db.DeletionAudits.Add(DeletionAudit.Record(cmd.UserId, DeletionAudit.Events.Resent, now));
        await db.SaveChangesAsync(ct);
        return new ResendDeletionResult(ResendDeletionOutcome.Resent, await reader.GetAsync(cmd.UserId, ct));
    }
}

/// <summary>Drops the unconfirmed (awaiting email) request; a scheduled deletion is left alone.</summary>
public sealed class CancelPendingDeletionHandler(DeletionDbContext db, DeletionStatusReader reader, TimeProvider time)
    : IRequestHandler<CancelPendingDeletionCommand, DeletionStatus>
{
    public async Task<DeletionStatus> Handle(CancelPendingDeletionCommand cmd, CancellationToken ct)
    {
        var dropped = await db.DeletionConfirmations
            .Where(c => c.UserId == cmd.UserId && c.UsedAt == null)
            .ExecuteDeleteAsync(ct);
        if (dropped > 0)
        {
            db.DeletionAudits.Add(DeletionAudit.Record(cmd.UserId, DeletionAudit.Events.Cancelled, time.GetUtcNow().UtcDateTime));
            await db.SaveChangesAsync(ct);
        }

        return await reader.GetAsync(cmd.UserId, ct);
    }
}

/// <summary>
/// Emails a code for <c>email_code</c> re-authentication to the address on file
/// (masked in the answer). At most <see cref="MaxPerWindow"/> per user per
/// <see cref="Window"/>; an account with no email on file is refused before
/// that budget is touched.
/// </summary>
public sealed class SendDeletionReauthCodeHandler(IAccountReauthenticator reauthenticator, IRateLimitStore rateLimits)
    : IRequestHandler<SendDeletionReauthCodeCommand, DeletionReauthCodeResult>
{
    public const int MaxPerWindow = 3;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    public async Task<DeletionReauthCodeResult> Handle(SendDeletionReauthCodeCommand cmd, CancellationToken ct)
    {
        var methods = await reauthenticator.GetMethodsAsync(cmd.UserId, ct);
        if (!methods.Contains(ReauthMethods.EmailCode))
            return new DeletionReauthCodeResult(DeletionReauthCodeOutcome.NoEmailOnFile);

        var decision = await rateLimits.TryConsumeAsync($"deletion-reauth-code:user:{cmd.UserId}", MaxPerWindow, Window, ct);
        if (!decision.Allowed)
            return new DeletionReauthCodeResult(DeletionReauthCodeOutcome.RateLimited, RetryAfterSeconds: decision.RetryAfterSeconds);

        var delivery = await reauthenticator.SendEmailCodeAsync(cmd.UserId, cmd.Language, ct);
        return delivery is null
            ? new DeletionReauthCodeResult(DeletionReauthCodeOutcome.NoEmailOnFile)
            : new DeletionReauthCodeResult(DeletionReauthCodeOutcome.Sent,
                DeletionStatusReader.Mask(delivery.SentTo), delivery.ExpiresInSeconds);
    }
}

/// <summary>
/// Re-authentication in front of every deletion request. Only failures count
/// towards the limit (<see cref="MaxFailures"/> per <see cref="Window"/> per
/// user); once reached, proofs are not even checked until the window ends.
/// </summary>
public sealed class VerifyDeletionReauthHandler(IAccountReauthenticator reauthenticator, IRateLimitStore rateLimits)
    : IRequestHandler<VerifyDeletionReauthCommand, DeletionReauthResult>
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    public async Task<DeletionReauthResult> Handle(VerifyDeletionReauthCommand cmd, CancellationToken ct)
    {
        var key = $"deletion-reauth-failures:user:{cmd.UserId}";
        var locked = await rateLimits.PeekAsync(key, MaxFailures, ct);
        if (!locked.Allowed)
            return new DeletionReauthResult(DeletionReauthDecision.RateLimited, locked.RetryAfterSeconds);

        switch (await reauthenticator.VerifyAsync(cmd.UserId, cmd.Proof, ct))
        {
            case ReauthOutcome.NotRequired:
            case ReauthOutcome.Verified:
                return new DeletionReauthResult(DeletionReauthDecision.Allowed);
            case ReauthOutcome.Required:
                return new DeletionReauthResult(DeletionReauthDecision.Required,
                    Methods: await reauthenticator.GetMethodsAsync(cmd.UserId, ct));
            default:
                await rateLimits.TryConsumeAsync(key, MaxFailures, Window, ct);
                return new DeletionReauthResult(DeletionReauthDecision.Failed);
        }
    }
}
