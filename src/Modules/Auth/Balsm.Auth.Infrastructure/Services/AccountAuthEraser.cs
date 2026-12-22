using Balsm.Auth.Domain.ValueObjects;
using Balsm.Auth.Infrastructure.Data;
using Balsm.SharedKernel.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Balsm.Auth.Infrastructure.Services;

/// <summary>Auth-side implementation of the account-erasure hook.</summary>
public sealed class AccountAuthEraser(AuthDbContext db) : IAccountAuthEraser
{
    public async Task<int> EraseForAccountAsync(Guid userId, CancellationToken ct = default)
    {
        // One transaction so a failure leaves neither half applied. The
        // execution strategy owns it when the provider retries on failure.
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            // Read the account's addresses before the identities go: they key
            // the lockout and pending-code rows that hold the same personal data.
            var subjects = await db.UserIdentities
                .AsNoTracking()
                .Where(i => i.UserId == userId && (i.Provider == "google" || i.Provider == "apple"))
                .Select(i => new { i.Provider, i.ProviderSubject })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            var googleSubs = subjects.Where(x => x.Provider == "google").Select(x => x.ProviderSubject.ToLowerInvariant()).ToList();
            var appleSubs = subjects.Where(x => x.Provider == "apple").Select(x => x.ProviderSubject.ToLowerInvariant()).ToList();
            await db.AccountLockouts
                .Where(l => (l.IdentifierType == "google_sub" && googleSubs.Contains(l.Identifier))
                    || (l.IdentifierType == "apple_sub" && appleSubs.Contains(l.Identifier)))
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
            var addresses = await CollectAddressesAsync(userId, ct).ConfigureAwait(false);
            if (addresses.Count > 0)
            {
                // Lockouts are written lowercased under the canonical form, but
                // match every spelling. Only email-typed rows; not counted.
                await db.AccountLockouts
                    .Where(l => l.IdentifierType == "email" && addresses.Contains(l.Identifier.ToLower()))
                    .ExecuteDeleteAsync(ct)
                    .ConfigureAwait(false);
                await db.OtpChallenges
                    .Where(c => addresses.Contains(c.EmailNormalized.ToLower()))
                    .ExecuteDeleteAsync(ct)
                    .ConfigureAwait(false);
            }
            var identities = await db.UserIdentities
                .Where(i => i.UserId == userId)
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
            var tokens = await db.UserRefreshTokens
                .Where(t => t.UserId == userId)
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
            // Pending re-authentication codes go too; they are not counted.
            await db.ReauthChallenges
                .Where(c => c.UserId == userId)
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return identities + tokens;
        }).ConfigureAwait(false);
    }

    /// Every lowercased spelling of the account's addresses: as typed, canonical,
    /// and the canonical form of each (covers Google/Apple identity snapshots).
    private async Task<List<string>> CollectAddressesAsync(Guid userId, CancellationToken ct)
    {
        var rows = await db.UserIdentities
            .AsNoTracking()
            .Where(i => i.UserId == userId)
            .Select(i => new { i.EmailNormalized, i.EmailCanonical })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
            foreach (var address in new[] { row.EmailNormalized, row.EmailCanonical })
            {
                if (string.IsNullOrWhiteSpace(address)) continue;
                set.Add(address.Trim().ToLowerInvariant());
                set.Add(EmailCanonical.From(address));
            }
        return [.. set];
    }
}
