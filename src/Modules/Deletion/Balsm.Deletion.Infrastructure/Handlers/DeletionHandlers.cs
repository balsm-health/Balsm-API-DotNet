using Balsm.Account.Domain.Entities;
using Balsm.Account.Infrastructure.Data;
using Balsm.Deletion.Application.Commands;
using Balsm.Deletion.Domain.Entities;
using Balsm.Deletion.Infrastructure.Data;
using Balsm.Deletion.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MediatR;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;

namespace Balsm.Deletion.Infrastructure.Handlers;

public sealed class IntakeDeletionHandler(
    DeletionDbContext db,
    AccountDbContext accountDb,
    IDeletionConfirmationMailer mailer,
    IConfiguration configuration,
    ILogger<IntakeDeletionHandler> logger)
    : IRequestHandler<IntakeDeletionCommand, IntakeDeletionResult>
{
    public async Task<IntakeDeletionResult> Handle(IntakeDeletionCommand cmd, CancellationToken ct)
    {
        var account = await accountDb.UserAccounts.FindAsync([cmd.UserId], ct)
            ?? throw new InvalidOperationException("Account not found");

        if (account.DeletionState == DeletionState.DELETION_REQUESTED)
            return new IntakeDeletionResult("none", account.DeletionGraceUntil); // idempotent

        // Production: the grace period starts only once the owner confirms from
        // the emailed single-use link. One active confirmation per account.
        if (configuration.GetValue("Deletion:ConfirmByEmail", false))
        {
            await db.DeletionConfirmations
                .Where(c => c.UserId == cmd.UserId && c.UsedAt == null)
                .ExecuteDeleteAsync(ct);
            var now = DateTime.UtcNow;
            var (confirmation, token) = DeletionConfirmation.Create(cmd.UserId, now);
            var linkBase = configuration["Otp:LinkBaseUrl"] ?? "http://localhost:5000";
            var link = $"{linkBase.TrimEnd('/')}/deletion/confirm?t={Uri.EscapeDataString(token)}";
            if (await mailer.SendAsync(cmd.UserId, link, ct))
            {
                db.DeletionConfirmations.Add(confirmation);
                await db.SaveChangesAsync(ct);
                return new IntakeDeletionResult("email", null);
            }

            logger.LogWarning("Deletion intake: no deliverable email for user {UserId}; using in-app confirmation", cmd.UserId);
        }

        var graceUntil = StartGracePeriod(account, db, cmd.CountryCode, cmd.ReasonCode);
        await accountDb.SaveChangesAsync(ct);
        await db.SaveChangesAsync(ct);
        return new IntakeDeletionResult("none", graceUntil);
    }

    /// <summary>Moves the account to DELETION_REQUESTED and records the deletion log.</summary>
    internal static DateTime StartGracePeriod(UserAccount account, DeletionDbContext db, string? countryCode, string? reasonCode)
    {
        var graceUntil = DateTime.UtcNow.AddDays(7);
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
public sealed class ConfirmDeletionHandler(DeletionDbContext db, AccountDbContext accountDb)
    : IRequestHandler<ConfirmDeletionCommand, DeletionConfirmOutcome>
{
    public async Task<DeletionConfirmOutcome> Handle(ConfirmDeletionCommand cmd, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cmd.Token)) return DeletionConfirmOutcome.Invalid;
        var hash = DeletionConfirmation.HashToken(cmd.Token);
        var confirmation = await db.DeletionConfirmations.FirstOrDefaultAsync(c => c.TokenHash == hash, ct);
        if (confirmation is null || confirmation.UsedAt is not null) return DeletionConfirmOutcome.Invalid;

        var now = DateTime.UtcNow;
        if (confirmation.IsExpired(now)) return DeletionConfirmOutcome.Expired;

        confirmation.MarkUsed(now);
        var account = await accountDb.UserAccounts.FindAsync([confirmation.UserId], ct);
        if (account is null)
        {
            await db.SaveChangesAsync(ct);
            return DeletionConfirmOutcome.Invalid;
        }

        if (account.DeletionState != DeletionState.DELETION_REQUESTED)
            IntakeDeletionHandler.StartGracePeriod(account, db, null, null);

        await accountDb.SaveChangesAsync(ct);
        await db.SaveChangesAsync(ct);
        return DeletionConfirmOutcome.Confirmed;
    }
}

public sealed class CancelDeletionHandler(AccountDbContext accountDb)
    : IRequestHandler<CancelDeletionCommand>
{
    public async Task Handle(CancelDeletionCommand cmd, CancellationToken ct)
    {
        var account = await accountDb.UserAccounts.FindAsync([cmd.UserId], ct)
            ?? throw new InvalidOperationException("Account not found");

        if (account.DeletionState != DeletionState.DELETION_REQUESTED)
            throw new InvalidOperationException("Account is not pending deletion");

        if (account.DeletionGraceUntil < DateTime.UtcNow)
            throw new InvalidOperationException("Grace period has expired");

        account.CancelDeletion();
        await accountDb.SaveChangesAsync(ct);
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
