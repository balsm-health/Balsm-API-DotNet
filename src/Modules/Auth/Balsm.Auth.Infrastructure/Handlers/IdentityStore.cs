using Balsm.Auth.Application.Commands;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Balsm.Auth.Infrastructure.Handlers;

/// Reads of a user's identities shared by the sign-in-method handlers.
internal static class IdentityStore
{
    /// The user's identities, locked for the rest of the open transaction:
    /// <c>FOR UPDATE</c> on Postgres; on SQLite the write transaction already
    /// serialises writers.
    public static Task<List<UserIdentity>> LockIdentitiesAsync(AuthDbContext db, Guid userId, CancellationToken ct) =>
        db.Database.IsNpgsql()
            ? db.UserIdentities
                .FromSqlInterpolated($"SELECT * FROM public.user_identities WHERE user_id = {userId} FOR UPDATE")
                .ToListAsync(ct)
            : db.UserIdentities.Where(i => i.UserId == userId).ToListAsync(ct);

    /// The user's sign-in methods, email first. Any of them can be disconnected
    /// while another is left; the last one cannot.
    public static async Task<IReadOnlyList<AccountIdentityDto>> ListAsync(AuthDbContext db, Guid userId, CancellationToken ct)
    {
        var identities = await db.UserIdentities.AsNoTracking()
            .Where(i => i.UserId == userId)
            .ToListAsync(ct).ConfigureAwait(false);
        var canDisconnect = identities.Count > 1;
        return identities
            .OrderBy(i => i.Provider == UserIdentity.EmailProvider ? 0 : 1)
            .ThenBy(i => i.CreatedAt)
            .Select(i => new AccountIdentityDto(
                i.Provider,
                i.EmailNormalized,
                DateTime.SpecifyKind(i.CreatedAt, DateTimeKind.Utc),
                canDisconnect,
                i.Provider == UserIdentity.EmailProvider && i.HasPassword))
            .ToList();
    }
}
