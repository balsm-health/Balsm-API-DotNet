using Balsm.Account.Domain.Entities;
using Balsm.Account.Infrastructure.Data;
using Balsm.Deletion.Application.Commands;
using Balsm.Deletion.Domain.Entities;
using Balsm.Deletion.Infrastructure.Data;
using Balsm.Deletion.Infrastructure.Services;
using Balsm.Infrastructure.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Balsm.Deletion.Infrastructure.Handlers;

public sealed class IntakeDeletionHandler(
    DeletionDbContext db,
    AccountDbContext accountDb,
    IDeletionConfirmationMailer mailer,
    IConfiguration configuration,
    TimeProvider time,
    ILogger<IntakeDeletionHandler> logger)
    : IRequestHandler<IntakeDeletionCommand, IntakeDeletionResult>
{
    public async Task<IntakeDeletionResult> Handle(IntakeDeletionCommand cmd, CancellationToken ct)
    {
        var account = await accountDb.UserAccounts.FindAsync([cmd.UserId], ct)
            ?? throw new InvalidOperationException("Account not found");

        if (account.DeletionState == DeletionState.DELETION_REQUESTED)
            return new IntakeDeletionResult("none", account.DeletionGraceUntil); // idempotent

        var now = time.GetUtcNow().UtcDateTime;

        // Production: the grace period starts only once the owner confirms from
        // the emailed single-use link. One active confirmation per account.
        if (configuration.GetValue("Deletion:ConfirmByEmail", false))
        {
            await db.DeletionConfirmations
                .Where(c => c.UserId == cmd.UserId && c.UsedAt == null)
                .ExecuteDeleteAsync(ct);
            var (confirmation, token) = DeletionConfirmation.Create(cmd.UserId, now, DeletionConfirmation.NormalizeLanguage(cmd.Language));
            var links = DeletionLinks.For(configuration, token);
            if (await mailer.SendAsync(cmd.UserId, links.Confirm, links.Cancel, confirmation.Language, ct))
            {
                db.DeletionConfirmations.Add(confirmation);
                db.DeletionAudits.Add(DeletionAudit.Record(cmd.UserId, DeletionAudit.Events.Requested, now));
                await db.SaveChangesAsync(ct);
                return new IntakeDeletionResult("email", null);
            }

            logger.LogWarning("Deletion intake: no deliverable email for user {UserId}; using in-app confirmation", cmd.UserId);
        }

        var graceUntil = StartGracePeriod(account, db, cmd.CountryCode, cmd.ReasonCode, now,
            DeletionOptions.From(configuration).GracePeriod);
        db.DeletionAudits.Add(DeletionAudit.Record(cmd.UserId, DeletionAudit.Events.Requested, now));
        await accountDb.SaveChangesAsync(ct);
        await db.SaveChangesAsync(ct);
        return new IntakeDeletionResult("none", graceUntil);
    }

    /// <summary>
    /// Moves the account to DELETION_REQUESTED and records the deletion log.
    /// <paramref name="gracePeriod"/> is <c>Deletion:GracePeriod</c> (7 days unless configured).
    /// </summary>
    internal static DateTime StartGracePeriod(
        UserAccount account, DeletionDbContext db, string? countryCode, string? reasonCode, DateTime now,
        TimeSpan gracePeriod)
    {
        var graceUntil = now.Add(gracePeriod);
        account.RequestDeletion(graceUntil);

        var userIdHash = Jobs.DeletionPurgeJob.ComputeHash(account.Id);
        // The account's country is the one on record; what the client sent is a
        // fallback for an account that has none.
        var country = !string.IsNullOrWhiteSpace(account.CountryCode) ? account.CountryCode : countryCode ?? string.Empty;
        db.DeletionLogs.Add(DeletionLog.Create(userIdHash, country, reasonCode));
        return graceUntil;
    }
}

/// <summary>Redeems an emailed deletion-confirmation token (single use, 24h).</summary>
public sealed class ConfirmDeletionHandler(
    DeletionDbContext db, AccountDbContext accountDb, IConfiguration configuration, TimeProvider time)
    : IRequestHandler<ConfirmDeletionCommand, ConfirmDeletionResult>
{
    public async Task<ConfirmDeletionResult> Handle(ConfirmDeletionCommand cmd, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var (confirmation, outcome) = await DeletionLinkTokens.RedeemableAsync(db, cmd.Token, now, ct);
        if (confirmation is null) return new ConfirmDeletionResult(outcome);

        confirmation.MarkUsed(now);
        var account = await accountDb.UserAccounts.FindAsync([confirmation.UserId], ct);
        if (account is null)
        {
            await db.SaveChangesAsync(ct);
            return new ConfirmDeletionResult(DeletionConfirmOutcome.Invalid);
        }

        if (account.DeletionState != DeletionState.DELETION_REQUESTED)
            IntakeDeletionHandler.StartGracePeriod(account, db, null, null, now,
                DeletionOptions.From(configuration).GracePeriod);
        db.DeletionAudits.Add(DeletionAudit.Record(account.Id, DeletionAudit.Events.Confirmed, now));

        await accountDb.SaveChangesAsync(ct);
        await db.SaveChangesAsync(ct);
        return new ConfirmDeletionResult(DeletionConfirmOutcome.Confirmed, account.DeletionGraceUntil);
    }
}

/// <summary>
/// The email's "Didn't request this?" link: drops the unconfirmed request, so
/// the token no longer confirms anything.
/// </summary>
public sealed class CancelDeletionByLinkHandler(DeletionDbContext db, TimeProvider time)
    : IRequestHandler<CancelDeletionByLinkCommand, DeletionLinkCancelOutcome>
{
    public async Task<DeletionLinkCancelOutcome> Handle(CancelDeletionByLinkCommand cmd, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var (confirmation, outcome) = await DeletionLinkTokens.RedeemableAsync(db, cmd.Token, now, ct);
        if (confirmation is null)
            return outcome == DeletionConfirmOutcome.Expired ? DeletionLinkCancelOutcome.Expired : DeletionLinkCancelOutcome.Invalid;

        db.DeletionConfirmations.Remove(confirmation);
        db.DeletionAudits.Add(DeletionAudit.Record(confirmation.UserId, DeletionAudit.Events.Cancelled, now));
        await db.SaveChangesAsync(ct);
        return DeletionLinkCancelOutcome.Cancelled;
    }
}

/// <summary>Looks up an emailed link token; an expired one is audited and dropped.</summary>
internal static class DeletionLinkTokens
{
    public static async Task<(DeletionConfirmation? Confirmation, DeletionConfirmOutcome Outcome)> RedeemableAsync(
        DeletionDbContext db, string token, DateTime now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token)) return (null, DeletionConfirmOutcome.Invalid);
        var hash = DeletionConfirmation.HashToken(token);
        var confirmation = await db.DeletionConfirmations.FirstOrDefaultAsync(c => c.TokenHash == hash, ct);
        if (confirmation is null || confirmation.UsedAt is not null) return (null, DeletionConfirmOutcome.Invalid);

        if (confirmation.IsExpired(now))
        {
            db.DeletionConfirmations.Remove(confirmation);
            db.DeletionAudits.Add(DeletionAudit.Record(confirmation.UserId, DeletionAudit.Events.Expired, now));
            await db.SaveChangesAsync(ct);
            return (null, DeletionConfirmOutcome.Expired);
        }

        return (confirmation, DeletionConfirmOutcome.Confirmed);
    }
}

public sealed class CancelDeletionHandler(AccountDbContext accountDb, DeletionDbContext db, TimeProvider time)
    : IRequestHandler<CancelDeletionCommand>
{
    public async Task Handle(CancelDeletionCommand cmd, CancellationToken ct)
    {
        var account = await accountDb.UserAccounts.FindAsync([cmd.UserId], ct)
            ?? throw new InvalidOperationException("Account not found");

        if (account.DeletionState != DeletionState.DELETION_REQUESTED)
            throw new InvalidOperationException("Account is not pending deletion");

        var now = time.GetUtcNow().UtcDateTime;
        if (account.DeletionGraceUntil < now)
            throw new InvalidOperationException("Grace period has expired");

        account.CancelDeletion();
        db.DeletionAudits.Add(DeletionAudit.Record(cmd.UserId, DeletionAudit.Events.Cancelled, now));
        await accountDb.SaveChangesAsync(ct);
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>
/// Immediate deletion (dev/staging only — gated by <c>Deletion:AllowImmediate</c>
/// in the controller). Records the request on the deletion log exactly as intake
/// does, then runs the nightly purge's per-account steps right away.
/// </summary>
public sealed class DeleteAccountImmediatelyHandler(
    AccountDbContext accountDb, DeletionDbContext db, AccountPurger purger)
    : IRequestHandler<DeleteAccountImmediatelyCommand, bool>
{
    public async Task<bool> Handle(DeleteAccountImmediatelyCommand cmd, CancellationToken ct)
    {
        var account = await accountDb.UserAccounts.FindAsync([cmd.UserId], ct);
        if (account is null)
            return true; // nothing left to erase

        var now = DateTime.UtcNow;
        if (account.DeletionState != DeletionState.DELETION_REQUESTED)
            account.RequestDeletion(now);

        var userIdHash = Jobs.DeletionPurgeJob.ComputeHash(cmd.UserId);
        if (!await db.DeletionLogs.AnyAsync(l => l.UserIdHash == userIdHash, ct))
            db.DeletionLogs.Add(DeletionLog.Create(userIdHash, account.CountryCode ?? string.Empty, null));
        db.DeletionAudits.Add(DeletionAudit.Record(cmd.UserId, DeletionAudit.Events.Requested, now));

        await accountDb.SaveChangesAsync(ct);
        await db.SaveChangesAsync(ct);

        // The user asked for the account to be gone now, so there is no retry
        // window: a failed Apple revoke is recorded as failed_final and the
        // auth data is erased anyway (giveUpOnRevoke: true).
        if (!await purger.PurgeAsync(account, giveUpOnRevoke: true, ct))
            return false;

        await accountDb.SaveChangesAsync(ct);
        return true;
    }
}
