using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.SharedKernel.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Balsm.Auth.Infrastructure.Services;

/// <summary>Auth-side lookup of an account's email (email identity first, then any provider's).</summary>
public sealed class AccountEmailLookup(AuthDbContext db) : IAccountEmailLookup
{
    public async Task<string?> GetEmailAsync(Guid userId, CancellationToken ct = default)
    {
        var emails = await db.UserIdentities.AsNoTracking()
            .Where(i => i.UserId == userId && i.EmailNormalized != null)
            .Select(i => new { i.Provider, i.EmailNormalized })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return emails.OrderBy(e => e.Provider == UserIdentity.EmailProvider ? 0 : 1)
            .Select(e => e.EmailNormalized)
            .FirstOrDefault();
    }
}
