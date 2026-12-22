using Balsm.Account.Application.Commands;
using Balsm.Account.Domain.Entities;
using Balsm.Account.Infrastructure.Data;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Balsm.Account.Infrastructure.Handlers;

public sealed class ClaimHandleHandler(AccountDbContext db)
    : IRequestHandler<ClaimHandleCommand, ClaimHandleResult>
{
    public async Task<ClaimHandleResult> Handle(ClaimHandleCommand cmd, CancellationToken ct)
    {
        var handle = cmd.Handle.ToLowerInvariant();

        // The handle is the primary key, so a released row is reused rather than
        // re-inserted. Active rows are never touched.
        var existing = await db.UsernameReservations
            .FirstOrDefaultAsync(r => r.HandleNormalized == handle, ct);

        if (existing is { IsActive: true })
            throw await ConflictAsync(handle, ct);

        if (existing is null)
            db.UsernameReservations.Add(UsernameReservation.Create(handle, cmd.UserId));
        else
            existing.Reclaim(cmd.UserId);

        var account = await db.UserAccounts.FindAsync([cmd.UserId], ct);
        account?.ClaimHandle(handle);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException or DbUpdateException)
        {
            // Lost a race: another user claimed (insert -> duplicate key) or
            // reclaimed (guarded update -> concurrency) the same handle first.
            // Concurrency exceptions derive from DbUpdateException; a different
            // failure with no winning row is rethrown.
            db.ChangeTracker.Clear();
            var taken = await db.UsernameReservations.AsNoTracking()
                .AnyAsync(r => r.HandleNormalized == handle && r.ReleasedAt == null, ct);
            if (!taken) throw;
            throw await ConflictAsync(handle, ct);
        }

        return new ClaimHandleResult(handle);
    }

    private async Task<HandleConflictException> ConflictAsync(string handle, CancellationToken ct) =>
        new(await SuggestAsync(handle, ct));

    private async Task<string[]> SuggestAsync(string handle, CancellationToken ct)
    {
        var candidates = new[] { $"{handle}_1", $"{handle}_2", $"{handle}_3" };
        var taken = await db.UsernameReservations
            .AsNoTracking()
            .Where(r => candidates.Contains(r.HandleNormalized) && r.ReleasedAt == null)
            .Select(r => r.HandleNormalized)
            .ToListAsync(ct);
        return candidates.Except(taken).Take(3).ToArray();
    }
}
