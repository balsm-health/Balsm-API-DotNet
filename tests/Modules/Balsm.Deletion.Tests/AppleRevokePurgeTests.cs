using Balsm.Account.Domain.Entities;
using Balsm.Account.Infrastructure.Data;
using Balsm.CareTeam.Infrastructure.Data;
using Balsm.Deletion.Domain.Entities;
using Balsm.Deletion.Infrastructure.Data;
using Balsm.Deletion.Infrastructure.Jobs;
using Balsm.SharedKernel.Contracts;
using Balsm.SharedKernel.Events;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Balsm.Deletion.Tests;

/// The purge revokes each account's Apple grant through the SharedKernel
/// contract and records the outcome on that account's deletion log.
public sealed class AppleRevokePurgeTests : IDisposable
{
    private readonly SqliteConnection _accountConn = Open();
    private readonly SqliteConnection _deletionConn = Open();
    private readonly SqliteConnection _careConn = Open();
    private readonly ServiceProvider _sp;
    private readonly FakeRevoker _revoker = new();
    private FakeAuthEraser? _authEraser;
    private bool _resolveFails;

    public AppleRevokePurgeTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IDomainEventDispatcher>());
        services.AddDbContext<AccountDbContext>(o => o.UseSqlite(_accountConn));
        services.AddDbContext<DeletionDbContext>(o => o.UseSqlite(_deletionConn));
        services.AddDbContext<CareTeamDbContext>(o => o.UseSqlite(_careConn));
        services.AddSingleton<IAppleGrantRevoker>(_revoker);
        services.AddSingleton(Substitute.For<IAccountFamilyLinkEraser>());
        _authEraser = new FakeAuthEraser(() => StatusOfAsync);
        services.AddScoped<IAccountAuthEraser>(_ =>
            _resolveFails ? throw new InvalidOperationException("not wired") : _authEraser);
        _sp = services.BuildServiceProvider();
        using var scope = _sp.CreateScope();
        scope.ServiceProvider.GetRequiredService<AccountDbContext>().Database.EnsureCreated();
        scope.ServiceProvider.GetRequiredService<DeletionDbContext>().Database.EnsureCreated();
        scope.ServiceProvider.GetRequiredService<CareTeamDbContext>().Database.EnsureCreated();
    }

    private static SqliteConnection Open()
    {
        var c = new SqliteConnection("Data Source=:memory:");
        c.Open();
        return c;
    }

    public void Dispose()
    {
        _sp.Dispose();
        _accountConn.Dispose();
        _deletionConn.Dispose();
        _careConn.Dispose();
    }

    private async Task<Guid> SeedExpiredAccountAsync(string? priorStatus = null, int graceEndedDaysAgo = 1)
    {
        using var scope = _sp.CreateScope();
        var accountDb = scope.ServiceProvider.GetRequiredService<AccountDbContext>();
        var deletionDb = scope.ServiceProvider.GetRequiredService<DeletionDbContext>();
        var account = UserAccount.Create("EG", "en");
        account.RequestDeletion(DateTime.UtcNow.AddDays(-graceEndedDaysAgo));
        accountDb.UserAccounts.Add(account);
        var log = DeletionLog.Create(DeletionPurgeJob.ComputeHash(account.Id), "EG");
        if (priorStatus is not null) log.SetAppleRevokeStatus(priorStatus);
        deletionDb.DeletionLogs.Add(log);
        await accountDb.SaveChangesAsync();
        await deletionDb.SaveChangesAsync();
        return account.Id;
    }

    private DeletionPurgeJob Job() =>
        new(_sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<DeletionPurgeJob>.Instance);

    private async Task<string?> StatusOfAsync(Guid userId)
    {
        using var scope = _sp.CreateScope();
        var hash = DeletionPurgeJob.ComputeHash(userId);
        return (await scope.ServiceProvider.GetRequiredService<DeletionDbContext>()
            .DeletionLogs.AsNoTracking().SingleAsync(l => l.UserIdHash == hash)).AppleRevokeStatus;
    }

    [Fact]
    public async Task Purge_RevokeFailsPastRetryWindow_RecordsFinalAndPurges()
    {
        var userId = await SeedExpiredAccountAsync(graceEndedDaysAgo: 6);
        _revoker.Results[userId] = "failed";

        await Job().PurgeAsync(CancellationToken.None);

        _authEraser!.Erased.Should().Equal(userId);
        // The status was already persisted when the auth rows were erased.
        _authEraser.StatusSeenAtErase[userId].Should().Be("failed_final");
        (await AccountsAsync(userId)).State.Should().BeNull();
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("config_missing")]
    public async Task Purge_RevokeFailsWithinRetryWindow_RecordsRetryingAndKeepsAccount(string outcome)
    {
        var userId = await SeedExpiredAccountAsync();
        _revoker.Results[userId] = outcome;

        await Job().PurgeAsync(CancellationToken.None);

        (await StatusOfAsync(userId)).Should().Be("failed_retrying");
        // The identity holding the token is kept so tomorrow's run can retry.
        _authEraser!.Erased.Should().BeEmpty();
        (await AccountsAsync(userId)).Should().Be((1, DeletionState.DELETION_REQUESTED));
    }

    [Fact]
    public async Task Purge_RetryingThenSucceeds_RecordsSucceeded()
    {
        var userId = await SeedExpiredAccountAsync(priorStatus: "failed_retrying");
        _revoker.Results[userId] = "revoked";

        await Job().PurgeAsync(CancellationToken.None);

        (await StatusOfAsync(userId)).Should().Be("succeeded");
        _authEraser!.Erased.Should().Equal(userId);
        (await AccountsAsync(userId)).State.Should().BeNull();
    }

    [Fact]
    public async Task Purge_RetryingThenFailsPastWindow_RecordsFinal()
    {
        var userId = await SeedExpiredAccountAsync(priorStatus: "failed_retrying", graceEndedDaysAgo: 6);
        _revoker.Results[userId] = "failed";

        await Job().PurgeAsync(CancellationToken.None);

        (await StatusOfAsync(userId)).Should().Be("failed_final");
        (await AccountsAsync(userId)).State.Should().BeNull();
    }

    private async Task<(int Total, DeletionState? State)> AccountsAsync(Guid userId)
    {
        using var scope = _sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccountDbContext>();
        return (await db.UserAccounts.CountAsync(),
            (await db.UserAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == userId))?.DeletionState);
    }

    [Fact]
    public async Task Purge_AuthEraserUnavailable_KeepsAccountForRetry()
    {
        var stuck = await SeedExpiredAccountAsync();
        _resolveFails = true;

        await Job().PurgeAsync(CancellationToken.None);

        (await AccountsAsync(stuck)).Should().Be((1, DeletionState.DELETION_REQUESTED));
    }

    [Fact]
    public async Task Purge_AuthEraserThrows_KeepsAccountForRetry()
    {
        var stuck = await SeedExpiredAccountAsync();
        var fine = await SeedExpiredAccountAsync();
        _authEraser!.ThrowsFor.Add(stuck);

        await Job().PurgeAsync(CancellationToken.None);

        (await AccountsAsync(stuck)).Should().Be((1, DeletionState.DELETION_REQUESTED));
        (await AccountsAsync(fine)).State.Should().BeNull();
    }

    [Fact]
    public async Task Purge_Retry_DoesNotOverwriteSucceededWithNotApplicable()
    {
        var userId = await SeedExpiredAccountAsync(priorStatus: "succeeded");
        // Identities are already gone on the retry, so the revoker sees none.
        _revoker.Results[userId] = "no_apple_identity";

        await Job().PurgeAsync(CancellationToken.None);

        (await StatusOfAsync(userId)).Should().Be("succeeded");
    }

    [Fact]
    public async Task Purge_RecordsAppleRevokeStatusOnDeletionLog()
    {
        var userId = await SeedExpiredAccountAsync();
        _revoker.Results[userId] = "revoked";

        await Job().PurgeAsync(CancellationToken.None);

        (await StatusOfAsync(userId)).Should().Be("succeeded");
        _revoker.Calls.Should().Equal(userId);
    }

    [Fact]
    public async Task Purge_RevokerFailsForOneAccount_StillPurgesTheRest()
    {
        var first = await SeedExpiredAccountAsync();
        var second = await SeedExpiredAccountAsync();
        _revoker.Results[first] = "failed";
        _revoker.Results[second] = "revoked";

        await Job().PurgeAsync(CancellationToken.None);

        (await AccountsAsync(first)).State.Should().Be(DeletionState.DELETION_REQUESTED);
        (await AccountsAsync(second)).State.Should().BeNull();
        (await StatusOfAsync(first)).Should().Be("failed_retrying");
        (await StatusOfAsync(second)).Should().Be("succeeded");
    }

    [Fact]
    public async Task Purge_RevokerThrows_KeepsAccountForRetry()
    {
        var userId = await SeedExpiredAccountAsync();
        _revoker.Throwing.Add(userId);

        await Job().PurgeAsync(CancellationToken.None);

        (await AccountsAsync(userId)).Should().Be((1, DeletionState.DELETION_REQUESTED));
        (await StatusOfAsync(userId)).Should().Be("failed_retrying");
    }

    /// <summary>Starts a 5-minute grace period (staging) that began <paramref name="minutesAgo"/> minutes ago.</summary>
    private async Task<Guid> SeedFiveMinuteGraceAsync(int minutesAgo)
    {
        using var scope = _sp.CreateScope();
        var accountDb = scope.ServiceProvider.GetRequiredService<AccountDbContext>();
        var deletionDb = scope.ServiceProvider.GetRequiredService<DeletionDbContext>();
        var account = UserAccount.Create("EG", "en");
        accountDb.UserAccounts.Add(account);
        Balsm.Deletion.Infrastructure.Handlers.IntakeDeletionHandler.StartGracePeriod(
            account, deletionDb, null, null, DateTime.UtcNow.AddMinutes(-minutesAgo), TimeSpan.FromMinutes(5));
        await accountDb.SaveChangesAsync();
        await deletionDb.SaveChangesAsync();
        return account.Id;
    }

    [Fact]
    public async Task Purge_AfterShortGracePeriodEnds_PurgesTheAccount()
    {
        var ended = await SeedFiveMinuteGraceAsync(minutesAgo: 6);
        var running = await SeedFiveMinuteGraceAsync(minutesAgo: 4);

        await Job().PurgeAsync(CancellationToken.None);

        (await AccountsAsync(ended)).State.Should().BeNull();
        (await AccountsAsync(running)).State.Should().Be(DeletionState.DELETION_REQUESTED);
    }

    private sealed class FakeAuthEraser(Func<Func<Guid, Task<string?>>> status) : IAccountAuthEraser
    {
        public List<Guid> Erased { get; } = [];
        public Dictionary<Guid, string?> StatusSeenAtErase { get; } = [];
        public HashSet<Guid> ThrowsFor { get; } = [];

        public async Task<int> EraseForAccountAsync(Guid userId, CancellationToken ct = default)
        {
            if (ThrowsFor.Contains(userId)) throw new InvalidOperationException("boom");
            Erased.Add(userId);
            StatusSeenAtErase[userId] = await status()(userId);
            return 1;
        }
    }

    private sealed class FakeRevoker : IAppleGrantRevoker
    {
        public Dictionary<Guid, string> Results { get; } = [];
        public HashSet<Guid> Throwing { get; } = [];
        public List<Guid> Calls { get; } = [];

        public Task<string> RevokeForAccountAsync(Guid userId, CancellationToken ct = default)
        {
            Calls.Add(userId);
            if (Throwing.Contains(userId)) throw new InvalidOperationException("boom");
            return Task.FromResult(Results.GetValueOrDefault(userId, "no_apple_identity"));
        }
    }
}
