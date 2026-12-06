using Balsm.Account.Domain.Entities;
using Balsm.CareTeam.Infrastructure.Data;
using Balsm.Account.Infrastructure.Data;
using Balsm.Deletion.Infrastructure.Data;
using Balsm.Deletion.Infrastructure.Services;
using Balsm.SharedKernel.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Balsm.Infrastructure.Configuration;
using NCrontab;
using System.Security.Cryptography;
using System.Text;

namespace Balsm.Deletion.Infrastructure.Jobs;

/// <summary>
/// Hard-purges accounts past their deletion grace period. FR-032. Runs on
/// <c>Deletion:PurgeCron</c> (UTC; nightly at 04:00 unless configured — staging
/// and local runs use every minute to match their short grace period).
/// Releases username reservations; retains deletion_log for 2 years (purge_at).
///
/// Runs never overlap within an instance: the loop awaits each run before it
/// computes the next occurrence, so a run longer than the interval just skips
/// the occurrences it covered.
/// </summary>
public sealed class DeletionPurgeJob : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<DeletionPurgeJob> _logger;
    private readonly string _cron;

    /// <summary>
    /// How long past the grace period a failed Apple revoke keeps the account
    /// for a nightly retry before the purge gives up and erases it anyway.
    /// </summary>
    internal static readonly TimeSpan AppleRevokeRetryWindow = TimeSpan.FromDays(5);

    public DeletionPurgeJob(
        IServiceScopeFactory scopeFactory, ILogger<DeletionPurgeJob> logger, IOptions<DeletionOptions>? options = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _cron = options?.Value.PurgeCron ?? DeletionOptions.DefaultPurgeCron;
    }

    /// <summary>Time from <paramref name="now"/> (UTC) to the next occurrence of <paramref name="cron"/>.</summary>
    internal static TimeSpan DelayUntilNextRun(string cron, DateTime now) =>
        CrontabSchedule.Parse(cron).GetNextOccurrence(now) - now;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTime.UtcNow;
            var delay = DelayUntilNextRun(_cron, now);
            var next = now + delay;

            _logger.LogDebug("Next deletion purge run at {Next:u} (in {Delay:hh\\:mm\\:ss})", next, delay);

            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (stoppingToken.IsCancellationRequested) break;

            try
            {
                await PurgeAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error during deletion purge job");
            }
        }
    }

    internal async Task PurgeAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var accountDb = scope.ServiceProvider.GetRequiredService<AccountDbContext>();
        var deletionDb = scope.ServiceProvider.GetRequiredService<DeletionDbContext>();
        var careTeamDb = scope.ServiceProvider.GetRequiredService<CareTeamDbContext>();

        var now = DateTime.UtcNow;

        // Accounts past grace period that are still in DELETION_REQUESTED
        var expired = await accountDb.UserAccounts
            .Where(a => a.DeletionState == DeletionState.DELETION_REQUESTED
                        && a.DeletionGraceUntil != null
                        && a.DeletionGraceUntil < now)
            .ToListAsync(ct);

        if (expired.Count == 0)
        {
            _logger.LogDebug("Deletion purge: no accounts past grace period");
            return;
        }

        _logger.LogInformation("Deletion purge: purging {Count} accounts", expired.Count);

        var purger = new AccountPurger(scope.ServiceProvider, _logger);
        var kept = 0;
        foreach (var account in expired)
        {
            // If the Apple revoke failed inside the retry window, or the auth
            // data could not be erased, the account is kept, still
            // DELETION_REQUESTED, so tomorrow's run retries it; the other
            // erasers are idempotent.
            var giveUpOnRevoke = account.DeletionGraceUntil!.Value + AppleRevokeRetryWindow < now;
            if (!await purger.PurgeAsync(account, giveUpOnRevoke, ct))
            {
                _logger.LogWarning("Deletion purge: auth data not erased for user {UserId}; account kept for retry", account.Id);
                kept++;
            }
        }

        await accountDb.SaveChangesAsync(ct);

        // Purge deletion_log entries past their retention window (2 years)
        var expiredLogs = await deletionDb.DeletionLogs
            .Where(l => l.PurgeAt < now)
            .ToListAsync(ct);

        if (expiredLogs.Count > 0)
        {
            deletionDb.DeletionLogs.RemoveRange(expiredLogs);
            await deletionDb.SaveChangesAsync(ct);
            _logger.LogInformation("Deletion purge: removed {Count} expired deletion log entries", expiredLogs.Count);
        }

        _logger.LogInformation("Deletion purge complete: purged {Count} accounts, kept {Kept} for retry", expired.Count - kept, kept);
    }

    /// <summary>
    /// Maps the revoker's outcome to the vocabulary deletion_log.apple_revoke_status
    /// accepts (CK_deletion_log_apple_revoke_status). A failure (including
    /// missing Apple config) is retried nightly until the retry window ends,
    /// then recorded as final.
    /// </summary>
    internal static string ToLogStatus(string outcome, bool giveUpOnRevoke) => outcome switch
    {
        "revoked" => "succeeded",
        "no_apple_identity" or "no_refresh_token" => "not_applicable",
        _ => giveUpOnRevoke ? "failed_final" : "failed_retrying",
    };

    /// <summary>The user-id hash the intake handler stamps on the deletion log.</summary>
    internal static string ComputeHash(Guid userId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId.ToString())));

    /// <summary>
    /// FR-512: hard-delete every care-team row for a purged account, tombstones
    /// included — IgnoreQueryFilters, or soft-deleted rows would survive the purge
    /// that is supposed to erase them.
    /// </summary>
    internal static async Task PurgeCareTeamAsync(
        CareTeamDbContext careTeamDb, Guid userId, CancellationToken ct)
    {
        await careTeamDb.CareProviders
            .IgnoreQueryFilters()
            .Where(p => p.UserId == userId)
            .ExecuteDeleteAsync(ct);

        await careTeamDb.CareTeamAuditLogs
            .Where(a => a.UserId == userId)
            .ExecuteDeleteAsync(ct);
    }
}
