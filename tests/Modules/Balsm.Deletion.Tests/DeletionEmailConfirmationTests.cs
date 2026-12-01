using Balsm.Account.Domain.Entities;
using Balsm.Account.Infrastructure.Data;
using Balsm.Deletion.Application.Commands;
using Balsm.Deletion.Domain.Entities;
using Balsm.Deletion.Infrastructure.Data;
using Balsm.Deletion.Infrastructure.Handlers;
using Balsm.Deletion.Infrastructure.Services;
using Balsm.SharedKernel.Events;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Balsm.Deletion.Tests;

/// Production: a deletion request starts the grace period only after the
/// account's owner confirms it from an emailed single-use link.
public sealed class DeletionEmailConfirmationTests : IDisposable
{
    private readonly SqliteConnection _accountConn = Open();
    private readonly SqliteConnection _deletionConn = Open();
    private readonly AccountDbContext _accountDb;
    private readonly DeletionDbContext _deletionDb;
    private readonly IDeletionConfirmationMailer _mailer = Substitute.For<IDeletionConfirmationMailer>();
    private string? _sentLink;

    public DeletionEmailConfirmationTests()
    {
        _accountDb = new AccountDbContext(new DbContextOptionsBuilder<AccountDbContext>().UseSqlite(_accountConn).Options,
            Substitute.For<IDomainEventDispatcher>());
        _deletionDb = new DeletionDbContext(new DbContextOptionsBuilder<DeletionDbContext>().UseSqlite(_deletionConn).Options,
            Substitute.For<IDomainEventDispatcher>());
        _accountDb.Database.EnsureCreated();
        _deletionDb.Database.EnsureCreated();
        _mailer.SendAsync(Arg.Any<Guid>(), Arg.Do<string>(l => _sentLink = l), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);
    }

    private static SqliteConnection Open()
    {
        var c = new SqliteConnection("Data Source=:memory:");
        c.Open();
        return c;
    }

    public void Dispose()
    {
        _accountDb.Dispose();
        _deletionDb.Dispose();
        _accountConn.Dispose();
        _deletionConn.Dispose();
    }

    private static IConfiguration Config(bool confirmByEmail) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Deletion:ConfirmByEmail"] = confirmByEmail.ToString(),
            ["Otp:LinkBaseUrl"] = "https://api.example.test",
        }).Build();

    private async Task<UserAccount> SeedAsync()
    {
        var account = UserAccount.Create("EG", "en");
        _accountDb.UserAccounts.Add(account);
        await _accountDb.SaveChangesAsync();
        return account;
    }

    private Task<IntakeDeletionResult> IntakeAsync(Guid userId, bool confirmByEmail = true) =>
        new IntakeDeletionHandler(_deletionDb, _accountDb, _mailer, Config(confirmByEmail), TimeProvider.System, NullLogger<IntakeDeletionHandler>.Instance)
            .Handle(new IntakeDeletionCommand(userId, null, null), CancellationToken.None);

    private async Task<DeletionConfirmOutcome> ConfirmAsync(string token) =>
        (await new ConfirmDeletionHandler(_deletionDb, _accountDb, Config(true), TimeProvider.System)
            .Handle(new ConfirmDeletionCommand(token), CancellationToken.None)).Outcome;

    private string Token() => Uri.UnescapeDataString(_sentLink!.Split("token=")[1]);

    [Fact]
    public async Task Intake_FlagOff_StartsGracePeriodWithoutEmail()
    {
        var account = await SeedAsync();

        var result = await IntakeAsync(account.Id, confirmByEmail: false);

        (result.Confirmation, account.DeletionState).Should().Be(("none", DeletionState.DELETION_REQUESTED));
        await _mailer.DidNotReceiveWithAnyArgs().SendAsync(default, default!, default!, default!, default);
    }

    [Fact]
    public async Task Intake_FlagOn_EmailsLinkOnceAndDoesNotStartGrace()
    {
        var account = await SeedAsync();

        var result = await IntakeAsync(account.Id);

        (result.Confirmation, result.GraceUntil, account.DeletionState)
            .Should().Be(("email", (DateTime?)null, DeletionState.ACTIVE));
        await _mailer.Received(1).SendAsync(account.Id,
            Arg.Is<string>(l => l.StartsWith("https://api.example.test/deletion/confirm?token=")),
            Arg.Is<string>(l => l.StartsWith("https://api.example.test/deletion/cancel?token=")),
            "en", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Intake_FlagOn_StoresOnlyTheTokenHash()
    {
        var account = await SeedAsync();

        await IntakeAsync(account.Id);

        var stored = await _deletionDb.DeletionConfirmations.SingleAsync();
        stored.TokenHash.Should().NotBe(Token()).And.Be(DeletionConfirmation.HashToken(Token()));
    }

    [Fact]
    public async Task Intake_FlagOnTwice_KeepsOneActiveConfirmation()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id);
        var first = Token();

        await IntakeAsync(account.Id);

        (await ConfirmAsync(first)).Should().Be(DeletionConfirmOutcome.Invalid);
    }

    [Fact]
    public async Task Intake_FlagOnNoEmail_FallsBackToInAppConfirmation()
    {
        var account = await SeedAsync();
        _mailer.SendAsync(account.Id, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(false);

        var result = await IntakeAsync(account.Id);

        (result.Confirmation, account.DeletionState).Should().Be(("none", DeletionState.DELETION_REQUESTED));
    }

    [Fact]
    public async Task Confirm_ValidToken_StartsGracePeriodAndLogs()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id);

        var outcome = await ConfirmAsync(Token());

        var reloaded = await _accountDb.UserAccounts.AsNoTracking().SingleAsync(a => a.Id == account.Id);
        (outcome, reloaded.DeletionState, await _deletionDb.DeletionLogs.CountAsync())
            .Should().Be((DeletionConfirmOutcome.Confirmed, DeletionState.DELETION_REQUESTED, 1));
    }

    [Fact]
    public async Task Confirm_UsedToken_IsRejected()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id);
        await ConfirmAsync(Token());

        (await ConfirmAsync(Token())).Should().Be(DeletionConfirmOutcome.Invalid);
    }

    [Fact]
    public async Task Confirm_ExpiredToken_IsRejected()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id);
        await _deletionDb.DeletionConfirmations.ExecuteUpdateAsync(
            s => s.SetProperty(c => c.ExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
        _deletionDb.ChangeTracker.Clear();

        (await ConfirmAsync(Token())).Should().Be(DeletionConfirmOutcome.Expired);
    }

    [Fact]
    public async Task Confirm_UnknownToken_IsRejected()
    {
        (await ConfirmAsync("not-a-token")).Should().Be(DeletionConfirmOutcome.Invalid);
    }
}
