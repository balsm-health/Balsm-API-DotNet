using Balsm.Account.Domain.Entities;
using Balsm.Account.Infrastructure.Data;
using Balsm.CareTeam.Infrastructure.Data;
using Balsm.Deletion.Application.Commands;
using Balsm.Deletion.Infrastructure.Data;
using Balsm.Deletion.Infrastructure.Handlers;
using Balsm.Deletion.Infrastructure.Jobs;
using Balsm.Deletion.Infrastructure.Services;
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

/// Immediate deletion (dev/staging only) runs the purge job's per-account steps now.
public sealed class ImmediateDeletionTests : IDisposable
{
    private readonly SqliteConnection _accountConn = Open();
    private readonly SqliteConnection _deletionConn = Open();
    private readonly SqliteConnection _careConn = Open();
    private readonly ServiceProvider _sp;
    private readonly IAppleGrantRevoker _revoker = Substitute.For<IAppleGrantRevoker>();
    private readonly IAccountAuthEraser _eraser = Substitute.For<IAccountAuthEraser>();
    private readonly IAccountFamilyLinkEraser _familyLinks = Substitute.For<IAccountFamilyLinkEraser>();

    public ImmediateDeletionTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IDomainEventDispatcher>());
        services.AddDbContext<AccountDbContext>(o => o.UseSqlite(_accountConn));
        services.AddDbContext<DeletionDbContext>(o => o.UseSqlite(_deletionConn));
        services.AddDbContext<CareTeamDbContext>(o => o.UseSqlite(_careConn));
        services.AddSingleton(_revoker);
        services.AddSingleton(_eraser);
        services.AddSingleton(_familyLinks);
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

    private async Task<Guid> SeedAccountAsync()
    {
        using var scope = _sp.CreateScope();
        var accountDb = scope.ServiceProvider.GetRequiredService<AccountDbContext>();
        var account = UserAccount.Create("EG", "en");
        accountDb.UserAccounts.Add(account);
        await accountDb.SaveChangesAsync();
        return account.Id;
    }

    private async Task<bool> RunAsync(Guid userId)
    {
        using var scope = _sp.CreateScope();
        var sp = scope.ServiceProvider;
        var handler = new DeleteAccountImmediatelyHandler(
            sp.GetRequiredService<AccountDbContext>(),
            sp.GetRequiredService<DeletionDbContext>(),
            new AccountPurger(sp, NullLogger<AccountPurger>.Instance));
        return await handler.Handle(new DeleteAccountImmediatelyCommand(userId), CancellationToken.None);
    }

    [Fact]
    public async Task Handle_ExistingAccount_RemovesAccountAndErasesAuth()
    {
        var userId = await SeedAccountAsync();
        _revoker.RevokeForAccountAsync(userId, Arg.Any<CancellationToken>()).Returns("revoked");

        var purged = await RunAsync(userId);

        purged.Should().BeTrue();
        using var scope = _sp.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<AccountDbContext>().UserAccounts.AnyAsync(a => a.Id == userId))
            .Should().BeFalse();
        await _eraser.Received(1).EraseForAccountAsync(userId, Arg.Any<CancellationToken>());
        await _familyLinks.Received(1).EraseForAccountAsync(userId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ExistingAccount_RecordsDeletionLogWithRevokeOutcome()
    {
        var userId = await SeedAccountAsync();
        _revoker.RevokeForAccountAsync(userId, Arg.Any<CancellationToken>()).Returns("revoked");

        await RunAsync(userId);

        using var scope = _sp.CreateScope();
        var hash = DeletionPurgeJob.ComputeHash(userId);
        var log = await scope.ServiceProvider.GetRequiredService<DeletionDbContext>()
            .DeletionLogs.SingleAsync(l => l.UserIdHash == hash);
        log.AppleRevokeStatus.Should().Be("succeeded");
    }

    [Fact]
    public async Task Handle_AppleRevokeFails_RecordsFinalAndStillPurges()
    {
        var userId = await SeedAccountAsync();
        _revoker.RevokeForAccountAsync(userId, Arg.Any<CancellationToken>()).Returns("failed");

        var purged = await RunAsync(userId);

        using var scope = _sp.CreateScope();
        var hash = DeletionPurgeJob.ComputeHash(userId);
        var log = await scope.ServiceProvider.GetRequiredService<DeletionDbContext>()
            .DeletionLogs.SingleAsync(l => l.UserIdHash == hash);
        (purged, log.AppleRevokeStatus).Should().Be((true, "failed_final"));
    }

    [Fact]
    public async Task Handle_AuthEraseFails_KeepsAccountAndReturnsFalse()
    {
        var userId = await SeedAccountAsync();
        _revoker.RevokeForAccountAsync(userId, Arg.Any<CancellationToken>()).Returns("no_apple_identity");
        _eraser.EraseForAccountAsync(userId, Arg.Any<CancellationToken>()).Returns<int>(_ => throw new InvalidOperationException("boom"));

        var purged = await RunAsync(userId);

        using var scope = _sp.CreateScope();
        var kept = await scope.ServiceProvider.GetRequiredService<AccountDbContext>().UserAccounts.AnyAsync(a => a.Id == userId);
        (purged, kept).Should().Be((false, true));
    }

    [Fact]
    public async Task Handle_UnknownAccount_ReturnsTrueWithoutCallingApple()
    {
        var purged = await RunAsync(Guid.NewGuid());

        purged.Should().BeTrue();
        await _revoker.DidNotReceiveWithAnyArgs().RevokeForAccountAsync(default, default);
    }
}
