using Balsm.Account.Domain.Entities;
using Balsm.Account.Infrastructure.Data;
using Balsm.CareTeam.Infrastructure.Data;
using Balsm.Deletion.Infrastructure.Data;
using Balsm.Deletion.Infrastructure.Jobs;
using Balsm.SharedKernel.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Balsm.Deletion.Infrastructure.Services;

/// <summary>
/// The per-account erasure steps shared by the nightly <see cref="DeletionPurgeJob"/>
/// and immediate (dev/staging-only) deletion: username release, care-team purge,
/// Apple grant revoke + its deletion-log status, auth erasure, account removal.
/// The caller saves the <see cref="AccountDbContext"/>.
/// </summary>
public sealed class AccountPurger
{
    private readonly IServiceProvider _services;
    private readonly ILogger _logger;

    /// <param name="services">Scoped provider; the Auth contracts are resolved lazily
    /// so an Auth wiring failure skips only the auth steps, never the other erasure.</param>
    public AccountPurger(IServiceProvider services, ILogger logger)
    {
        _services = services;
        _logger = logger;
    }

    /// <summary>
    /// Erases one account. Returns false when its auth data is not gone (a failed
    /// Apple revoke inside the retry window, or the auth eraser failed); the
    /// account is then left in place for a retry.
    /// </summary>
    public async Task<bool> PurgeAsync(UserAccount account, bool giveUpOnRevoke, CancellationToken ct)
    {
        var accountDb = _services.GetRequiredService<AccountDbContext>();
        var deletionDb = _services.GetRequiredService<DeletionDbContext>();
        var careTeamDb = _services.GetRequiredService<CareTeamDbContext>();

        // Release username so it can be reclaimed
        var reservation = await accountDb.UsernameReservations
            .FirstOrDefaultAsync(r => r.UserId == account.Id && r.ReleasedAt == null, ct);
        reservation?.Release();

        // Cloud PHI mirror: care-team rows and their audit trail (FR-512).
        await DeletionPurgeJob.PurgeCareTeamAsync(careTeamDb, account.Id, ct);

        // Family links: end every open link and purge the sealed emergency
        // cards on them, both directions (Identity, via SharedKernel contract).
        await _services.GetRequiredService<IAccountFamilyLinkEraser>().EraseForAccountAsync(account.Id, ct);

        // Auth data: revoke the Apple grant (and record the outcome on the
        // deletion log) before erasing the identities that hold its token.
        if (!await EraseAuthAsync(deletionDb, account.Id, giveUpOnRevoke, ct))
            return false;

        // Hard-delete the account record (GDPR right-to-erasure)
        accountDb.UserAccounts.Remove(account);
        return true;
    }

    /// <summary>
    /// Returns true when the account's auth data is gone. A failed Apple revoke
    /// is recorded as failed_retrying and keeps the auth data (the identity
    /// holds the only copy of the token) unless <paramref name="giveUpOnRevoke"/>,
    /// when it is recorded as failed_final and the auth data is erased.
    /// </summary>
    private async Task<bool> EraseAuthAsync(
        DeletionDbContext deletionDb, Guid userId, bool giveUpOnRevoke, CancellationToken ct)
    {
        var retryRevoke = false;
        try
        {
            var revoker = _services.GetRequiredService<IAppleGrantRevoker>();
            string status;
            try
            {
                status = await revoker.RevokeForAccountAsync(userId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Apple revoke threw for user {UserId}", userId);
                status = "failed";
            }

            var logStatus = DeletionPurgeJob.ToLogStatus(status, giveUpOnRevoke);
            retryRevoke = logStatus == "failed_retrying";

            // Persist the outcome now: the Apple call cannot be undone, so the
            // record of it must not depend on a later save succeeding.
            var hash = DeletionPurgeJob.ComputeHash(userId);
            var log = await deletionDb.DeletionLogs.FirstOrDefaultAsync(l => l.UserIdHash == hash, ct);
            if (log is null)
            {
                _logger.LogWarning("Deletion purge: no deletion log for user {UserId}; Apple revoke status {Status} not recorded",
                    userId, status);
            }
            else
            {
                // A retry sees no identity or token (already erased or revoked):
                // keep the status an earlier run recorded instead of overwriting
                // it. failed_retrying still moves on to succeeded or failed_final.
                if (!(logStatus == "not_applicable" && log.AppleRevokeStatus is not null))
                {
                    log.SetAppleRevokeStatus(logStatus);
                    await deletionDb.SaveChangesAsync(ct);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Apple revoke step failed for user {UserId}", userId);
        }

        if (retryRevoke) return false;

        try
        {
            var eraser = _services.GetRequiredService<IAccountAuthEraser>();
            await eraser.EraseForAccountAsync(userId, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Auth erasure failed for user {UserId}", userId);
            return false;
        }
    }
}
