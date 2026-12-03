using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.SharedKernel.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Balsm.Auth.Infrastructure.Services;

/// <summary>Auth-side lookup of an account's email (email identity first, then any provider's).</summary>
public sealed class AccountEmailLookup(AuthDbContext db) : IAccountEmailLookup
{
    public Task<string?> GetEmailAsync(Guid userId, CancellationToken ct = default) => FindAsync(db, userId, ct);

    /// <summary>
    /// The address on file: the email identity's, else an Apple/Google email
    /// snapshot (an Apple private relay address included). Null when none.
    /// </summary>
    internal static async Task<string?> FindAsync(AuthDbContext db, Guid userId, CancellationToken ct)
    {
        var emails = await db.UserIdentities.AsNoTracking()
            .Where(i => i.UserId == userId && i.EmailNormalized != null && i.EmailNormalized != "")
            .Select(i => new { i.Provider, i.EmailNormalized })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return emails.OrderBy(e => e.Provider == UserIdentity.EmailProvider ? 0 : 1)
            .Select(e => e.EmailNormalized)
            .FirstOrDefault();
    }
}
