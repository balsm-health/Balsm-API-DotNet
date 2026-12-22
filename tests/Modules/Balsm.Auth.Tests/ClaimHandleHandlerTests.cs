using Balsm.Account.Application.Commands;
using Balsm.Account.Domain.Entities;
using Balsm.Account.Infrastructure.Data;
using Balsm.Account.Infrastructure.Handlers;
using Balsm.SharedKernel.Events;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Balsm.Auth.Tests;

/// Claiming a handle whose reservation row already exists (released by an
/// account purge or a handle change) must reuse the row: the handle is the
/// primary key, so a second insert would fail with a duplicate key.
public sealed class ClaimHandleHandlerTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"claim-{Guid.NewGuid():N}.db");
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();

    public ClaimHandleHandlerTests()
    {
        using var db = NewDb();
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }

    private AccountDbContext NewDb() => new(
        new DbContextOptionsBuilder<AccountDbContext>().UseSqlite($"Data Source={_path}").Options,
        new NullDispatcher());

    private async Task SeedAsync(bool released)
    {
        await using var db = NewDb();
        var r = UsernameReservation.Create("jane", _owner);
        if (released) r.Release();
        db.UsernameReservations.Add(r);
        await db.SaveChangesAsync();
    }

    private async Task<ClaimHandleResult> ClaimAsync(Guid userId, AccountDbContext? db = null)
    {
        var ctx = db ?? NewDb();
        try { return await new ClaimHandleHandler(ctx).Handle(new ClaimHandleCommand(userId, "Jane"), default); }
        finally { if (db is null) await ctx.DisposeAsync(); }
    }

    private async Task<UsernameReservation> RowAsync()
    {
        await using var db = NewDb();
        return await db.UsernameReservations.AsNoTracking().SingleAsync();
    }

    [Fact]
    public async Task Claim_with_no_row_inserts_one()
    {
        (await ClaimAsync(_other)).Handle.Should().Be("jane");
        var row = await RowAsync();
        row.UserId.Should().Be(_other);
        row.IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task Claim_after_release_by_a_different_user_reuses_the_row()
    {
        await SeedAsync(released: true);
        await ClaimAsync(_other);
        var row = await RowAsync();
        row.UserId.Should().Be(_other);
        row.ReleasedAt.Should().BeNull();
    }

    [Fact]
    public async Task Claim_after_release_by_the_same_user_reuses_the_row()
    {
        await SeedAsync(released: true);
        await ClaimAsync(_owner);
        var row = await RowAsync();
        row.UserId.Should().Be(_owner);
        row.IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task Claim_of_an_active_handle_still_conflicts_and_keeps_the_owner()
    {
        await SeedAsync(released: false);
        var act = () => ClaimAsync(_other);
        await act.Should().ThrowAsync<HandleConflictException>();
        (await RowAsync()).UserId.Should().Be(_owner);
    }

    [Fact]
    public async Task Concurrent_reclaim_of_a_released_handle_has_one_winner()
    {
        await SeedAsync(released: true);

        // The loser has read the released row; the winner then reclaims it before
        // the loser's SaveChanges runs.
        var race = new RaceInterceptor(() => ClaimAsync(_owner));
        await using var loserDb = new AccountDbContext(
            new DbContextOptionsBuilder<AccountDbContext>()
                .UseSqlite($"Data Source={_path}").AddInterceptors(race).Options,
            new NullDispatcher());

        var loser = () => ClaimAsync(_other, loserDb);
        await loser.Should().ThrowAsync<HandleConflictException>();

        var row = await RowAsync();
        row.UserId.Should().Be(_owner);
        row.IsActive.Should().BeTrue();
    }

    private sealed class RaceInterceptor(Func<Task> winner) : SaveChangesInterceptor
    {
        private bool _fired;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (!_fired)
            {
                _fired = true;
                await winner();
            }
            return result;
        }
    }

    private sealed class NullDispatcher : IDomainEventDispatcher
    {
        public Task DispatchEventsAsync(IEnumerable<IDomainEvent> events, CancellationToken ct = default) => Task.CompletedTask;
    }
}
