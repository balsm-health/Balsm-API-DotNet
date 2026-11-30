using Balsm.Account.Domain.Entities;
using Balsm.Account.Infrastructure.Data;
using Balsm.Deletion.Application.Commands;
using Balsm.Deletion.Domain.Entities;
using Balsm.Deletion.Infrastructure.Data;
using Balsm.Deletion.Infrastructure.Services;
using MediatR;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;

namespace Balsm.Deletion.Infrastructure.Handlers;

public sealed class IntakeDeletionHandler(DeletionDbContext db, AccountDbContext accountDb)
    : IRequestHandler<IntakeDeletionCommand>
{
    public async Task Handle(IntakeDeletionCommand cmd, CancellationToken ct)
    {
        var account = await accountDb.UserAccounts.FindAsync([cmd.UserId], ct)
            ?? throw new InvalidOperationException("Account not found");

        if (account.DeletionState == DeletionState.DELETION_REQUESTED)
            return; // idempotent

        account.RequestDeletion(DateTime.UtcNow.AddDays(7));

        var userIdHash = Jobs.DeletionPurgeJob.ComputeHash(cmd.UserId);
        // The account's country is the one on record; what the client sent is a
        // fallback for an account that has none.
        var country = !string.IsNullOrWhiteSpace(account.CountryCode) ? account.CountryCode : cmd.CountryCode ?? string.Empty;
        var log = DeletionLog.Create(userIdHash, country, cmd.ReasonCode);
        db.DeletionLogs.Add(log);

        await accountDb.SaveChangesAsync(ct);
        await db.SaveChangesAsync(ct);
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
