using Balsm.Account.Domain.Entities;
using Balsm.Account.Infrastructure.Data;
using Balsm.Deletion.Application.Commands;
using Balsm.Deletion.Domain.Entities;
using Balsm.Deletion.Infrastructure.Data;
using Balsm.Deletion.Infrastructure.Handlers;
using Balsm.Deletion.Infrastructure.Services;
using Balsm.Infrastructure.RateLimit;
using Balsm.SharedKernel.Contracts;
using Balsm.SharedKernel.Events;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Balsm.Deletion.Tests;

/// The emailed-confirmation request after intake: status, resend, dropping it
/// (in the app or from the email's cancel link), its language, its audit trail,
/// and the re-authentication gate in front of every deletion request.
public sealed class DeletionRequestLifecycleTests : IDisposable
{
    private readonly SqliteConnection _accountConn = Open();
    private readonly SqliteConnection _deletionConn = Open();
    private readonly AccountDbContext _accountDb;
    private readonly DeletionDbContext _db;
    private readonly IDeletionConfirmationMailer _mailer = Substitute.For<IDeletionConfirmationMailer>();
    private readonly IAccountEmailLookup _emails = Substitute.For<IAccountEmailLookup>();
    private readonly IAccountReauthenticator _reauth = Substitute.For<IAccountReauthenticator>();
    private readonly IRateLimitStore _rateLimits = new InMemoryRateLimitStore(new MemoryCache(new MemoryCacheOptions()));
    private readonly FakeTime _time = new(new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero));
    private readonly List<(string Confirm, string Cancel, string Language)> _sent = [];

    public DeletionRequestLifecycleTests()
    {
        _accountDb = new AccountDbContext(new DbContextOptionsBuilder<AccountDbContext>().UseSqlite(_accountConn).Options,
            Substitute.For<IDomainEventDispatcher>());
        _db = new DeletionDbContext(new DbContextOptionsBuilder<DeletionDbContext>().UseSqlite(_deletionConn).Options,
            Substitute.For<IDomainEventDispatcher>());
        _accountDb.Database.EnsureCreated();
        _db.Database.EnsureCreated();
        _mailer.SendAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                _sent.Add((ci.ArgAt<string>(1), ci.ArgAt<string>(2), ci.ArgAt<string>(3)));
                return true;
            });
        _emails.GetEmailAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns("mona@gmail.com");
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
        _db.Dispose();
        _accountConn.Dispose();
        _deletionConn.Dispose();
    }

    private static IConfiguration Config() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Deletion:ConfirmByEmail"] = "true",
            ["Otp:LinkBaseUrl"] = "https://api.example.test",
        }).Build();

    private async Task<UserAccount> SeedAsync()
    {
        var account = UserAccount.Create("EG", "en");
        _accountDb.UserAccounts.Add(account);
        await _accountDb.SaveChangesAsync();
        return account;
    }

    private DeletionStatusReader Reader() => new(_db, _accountDb, _emails, _time);

    private Task<IntakeDeletionResult> IntakeAsync(Guid userId, string? language = null) =>
        new IntakeDeletionHandler(_db, _accountDb, _mailer, Config(), _time, NullLogger<IntakeDeletionHandler>.Instance)
            .Handle(new IntakeDeletionCommand(userId, null, null, language), CancellationToken.None);

    private Task<DeletionStatus> StatusAsync(Guid userId) =>
        new GetDeletionStatusHandler(Reader()).Handle(new GetDeletionStatusQuery(userId), CancellationToken.None);

    private Task<ResendDeletionResult> ResendAsync(Guid userId) =>
        new ResendDeletionConfirmationHandler(_db, Reader(), _mailer, Config(), _rateLimits, _time)
            .Handle(new ResendDeletionConfirmationCommand(userId), CancellationToken.None);

    private Task<DeletionStatus> CancelPendingAsync(Guid userId) =>
        new CancelPendingDeletionHandler(_db, Reader(), _time)
            .Handle(new CancelPendingDeletionCommand(userId), CancellationToken.None);

    private Task<DeletionLinkCancelOutcome> CancelByLinkAsync(string token) =>
        new CancelDeletionByLinkHandler(_db, _time).Handle(new CancelDeletionByLinkCommand(token), CancellationToken.None);

    private Task<ConfirmDeletionResult> ConfirmAsync(string token) =>
        new ConfirmDeletionHandler(_db, _accountDb, Config(), _time).Handle(new ConfirmDeletionCommand(token), CancellationToken.None);

    private Task<DeletionReauthResult> ReauthAsync(Guid userId, ReauthProof? proof) =>
        new VerifyDeletionReauthHandler(_reauth, _rateLimits).Handle(new VerifyDeletionReauthCommand(userId, proof), CancellationToken.None);

    private Task<DeletionReauthCodeResult> SendReauthCodeAsync(Guid userId, string? language = "en") =>
        new SendDeletionReauthCodeHandler(_reauth, _rateLimits)
            .Handle(new SendDeletionReauthCodeCommand(userId, language), CancellationToken.None);

    private void Offers(Guid userId, params string[] methods) =>
        _reauth.GetMethodsAsync(userId, Arg.Any<CancellationToken>()).Returns(methods);

    private string LastToken() => Uri.UnescapeDataString(_sent[^1].Confirm.Split("token=")[1]);

    private async Task<string[]> AuditAsync(Guid userId) =>
        await _db.DeletionAudits.AsNoTracking().Where(a => a.UserId == userId)
            .OrderBy(a => a.CreatedAt).Select(a => a.Event).ToArrayAsync();

    // ── Status ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Status_NoRequest_IsNone()
    {
        var account = await SeedAsync();

        (await StatusAsync(account.Id)).Should().Be(DeletionStatus.None);
    }

    [Fact]
    public async Task Status_AwaitingEmail_ShowsMaskedAddressAndExpiry()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id);

        var status = await StatusAsync(account.Id);

        status.Should().Be(new DeletionStatus(DeletionStates.AwaitingEmailConfirmation, "m***@g***.com",
            _time.GetUtcNow().UtcDateTime + DeletionConfirmation.Lifetime, null));
    }

    [Fact]
    public async Task Status_Scheduled_ShowsGraceUntil()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id);
        await ConfirmAsync(LastToken());

        var status = await StatusAsync(account.Id);

        (status.State, status.GraceUntil.HasValue, status.EmailSentTo).Should().Be((DeletionStates.Scheduled, true, (string?)null));
    }

    [Fact]
    public async Task Status_LinkExpired_IsNoneAndAuditsExpiredOnce()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id);
        _time.Advance(DeletionConfirmation.Lifetime + TimeSpan.FromMinutes(1));

        var status = await StatusAsync(account.Id);
        await StatusAsync(account.Id);

        (status.State, await AuditAsync(account.Id))
            .Should().BeEquivalentTo((DeletionStates.None, new[] { "requested", "expired" }), o => o.WithStrictOrdering());
    }

    [Theory]
    [InlineData("mona@gmail.com", "m***@g***.com")]
    [InlineData("a@b.co.uk", "a***@b***.uk")]
    [InlineData("x@localhost", "x***@l***")]
    [InlineData("broken", "***")]
    public void Mask_KeepsOnlyFirstLettersAndTld(string email, string masked)
    {
        DeletionStatusReader.Mask(email).Should().Be(masked);
    }

    // ── Resend ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Resend_Pending_SendsNewLinkAndOldOneStopsWorking()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id);
        var first = LastToken();

        var result = await ResendAsync(account.Id);

        (result.Outcome, result.Status!.State, LastToken() != first, (await ConfirmAsync(first)).Outcome)
            .Should().Be((ResendDeletionOutcome.Resent, DeletionStates.AwaitingEmailConfirmation, true, DeletionConfirmOutcome.Invalid));
    }

    [Fact]
    public async Task Resend_NewLink_Confirms()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id);
        await ResendAsync(account.Id);

        (await ConfirmAsync(LastToken())).Outcome.Should().Be(DeletionConfirmOutcome.Confirmed);
    }

    [Fact]
    public async Task Resend_KeepsTheRequestLanguage()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id, "ar-EG");

        await ResendAsync(account.Id);

        _sent.Select(s => s.Language).Should().Equal("ar", "ar");
    }

    [Fact]
    public async Task Resend_NothingPending_IsNoPendingConfirmation()
    {
        var account = await SeedAsync();

        (await ResendAsync(account.Id)).Outcome.Should().Be(ResendDeletionOutcome.NoPendingConfirmation);
    }

    [Fact]
    public async Task Resend_FourthWithinAnHour_IsRateLimited()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id);
        for (var i = 0; i < ResendDeletionConfirmationHandler.MaxPerHour; i++) await ResendAsync(account.Id);

        var result = await ResendAsync(account.Id);

        (result.Outcome, result.RetryAfterSeconds > 0).Should().Be((ResendDeletionOutcome.RateLimited, true));
    }

    [Fact]
    public async Task Resend_IsAudited()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id);

        await ResendAsync(account.Id);

        (await AuditAsync(account.Id)).Should().Equal("requested", "resent");
    }

    // ── Cancel pending (in the app) ───────────────────────────────────────

    [Fact]
    public async Task CancelPending_DropsRequestAndAuditsCancelled()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id);
        var token = LastToken();

        var status = await CancelPendingAsync(account.Id);

        (status, (await ConfirmAsync(token)).Outcome, (await AuditAsync(account.Id)).Last())
            .Should().Be((DeletionStatus.None, DeletionConfirmOutcome.Invalid, "cancelled"));
    }

    [Fact]
    public async Task CancelPending_NothingPending_IsNoneWithoutAudit()
    {
        var account = await SeedAsync();

        var status = await CancelPendingAsync(account.Id);

        (status, (await AuditAsync(account.Id)).Length).Should().Be((DeletionStatus.None, 0));
    }

    // ── Cancel from the email ("Didn't request this?") ────────────────────

    [Fact]
    public async Task CancelByLink_Pending_InvalidatesTokenAndAudits()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id);
        var token = LastToken();

        var outcome = await CancelByLinkAsync(token);

        (outcome, (await ConfirmAsync(token)).Outcome, (await StatusAsync(account.Id)).State, (await AuditAsync(account.Id)).Last())
            .Should().Be((DeletionLinkCancelOutcome.Cancelled, DeletionConfirmOutcome.Invalid, DeletionStates.None, "cancelled"));
    }

    [Fact]
    public async Task CancelByLink_Unknown_IsInvalid()
    {
        (await CancelByLinkAsync("nope")).Should().Be(DeletionLinkCancelOutcome.Invalid);
    }

    [Fact]
    public async Task CancelByLink_Expired_IsExpiredAndAudited()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id);
        _time.Advance(DeletionConfirmation.Lifetime + TimeSpan.FromMinutes(1));

        var outcome = await CancelByLinkAsync(LastToken());

        (outcome, (await AuditAsync(account.Id)).Last()).Should().Be((DeletionLinkCancelOutcome.Expired, "expired"));
    }

    // ── Language + audit on intake / confirm ──────────────────────────────

    [Theory]
    [InlineData("ar-EG,ar;q=0.9,en;q=0.8", "ar")]
    [InlineData("ar", "ar")]
    [InlineData("en-US", "en")]
    [InlineData("fr", "en")]
    [InlineData(null, "en")]
    public async Task Intake_EmailLanguage_FollowsRequestLanguage(string? acceptLanguage, string expected)
    {
        var account = await SeedAsync();

        await IntakeAsync(account.Id, acceptLanguage);

        (_sent.Single().Language, (await _db.DeletionConfirmations.SingleAsync()).Language).Should().Be((expected, expected));
    }

    [Fact]
    public async Task Intake_ThenConfirm_AuditsRequestedThenConfirmed()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id);

        await ConfirmAsync(LastToken());

        (await AuditAsync(account.Id)).Should().Equal("requested", "confirmed");
    }

    [Fact]
    public async Task Confirm_Expired_AuditsExpired()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id);
        _time.Advance(DeletionConfirmation.Lifetime + TimeSpan.FromMinutes(1));

        var result = await ConfirmAsync(LastToken());

        (result.Outcome, (await AuditAsync(account.Id)).Last()).Should().Be((DeletionConfirmOutcome.Expired, "expired"));
    }

    [Fact]
    public async Task Confirm_Valid_ReturnsGraceUntil()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id);

        var result = await ConfirmAsync(LastToken());

        result.GraceUntil.Should().NotBeNull();
    }

    [Fact]
    public async Task Audit_HoldsNoEmail()
    {
        var account = await SeedAsync();
        await IntakeAsync(account.Id);
        await ResendAsync(account.Id);
        await CancelPendingAsync(account.Id);

        var columns = _db.Model.FindEntityType(typeof(DeletionAudit))!.GetProperties().Select(p => p.Name);
        columns.Should().BeEquivalentTo("Id", "UserId", "Event", "CreatedAt");
    }

    // ── Re-authentication gate ────────────────────────────────────────────

    [Theory]
    [InlineData(ReauthOutcome.NotRequired, DeletionReauthDecision.Allowed)]
    [InlineData(ReauthOutcome.Verified, DeletionReauthDecision.Allowed)]
    [InlineData(ReauthOutcome.Required, DeletionReauthDecision.Required)]
    [InlineData(ReauthOutcome.Failed, DeletionReauthDecision.Failed)]
    public async Task Reauth_MapsOutcome(ReauthOutcome outcome, DeletionReauthDecision expected)
    {
        var userId = Guid.NewGuid();
        _reauth.VerifyAsync(userId, Arg.Any<ReauthProof?>(), Arg.Any<CancellationToken>()).Returns(outcome);

        (await ReauthAsync(userId, new ReauthProof("password", "x"))).Decision.Should().Be(expected);
    }

    [Fact]
    public async Task Reauth_SixthFailureWithinWindow_IsRateLimitedWithoutChecking()
    {
        var userId = Guid.NewGuid();
        _reauth.VerifyAsync(userId, Arg.Any<ReauthProof?>(), Arg.Any<CancellationToken>()).Returns(ReauthOutcome.Failed);
        for (var i = 0; i < VerifyDeletionReauthHandler.MaxFailures; i++)
            await ReauthAsync(userId, new ReauthProof("password", "wrong"));

        var result = await ReauthAsync(userId, new ReauthProof("password", "right"));

        (result.Decision, result.RetryAfterSeconds > 0).Should().Be((DeletionReauthDecision.RateLimited, true));
        await _reauth.Received(VerifyDeletionReauthHandler.MaxFailures)
            .VerifyAsync(userId, Arg.Any<ReauthProof?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reauth_Successes_DoNotCountTowardsTheLimit()
    {
        var userId = Guid.NewGuid();
        _reauth.VerifyAsync(userId, Arg.Any<ReauthProof?>(), Arg.Any<CancellationToken>()).Returns(ReauthOutcome.Verified);
        for (var i = 0; i < VerifyDeletionReauthHandler.MaxFailures + 2; i++)
            await ReauthAsync(userId, new ReauthProof("password", "right"));

        (await ReauthAsync(userId, new ReauthProof("password", "right"))).Decision.Should().Be(DeletionReauthDecision.Allowed);
    }

    [Fact]
    public async Task Reauth_Required_ListsTheAccountsMethods()
    {
        var userId = Guid.NewGuid();
        _reauth.VerifyAsync(userId, Arg.Any<ReauthProof?>(), Arg.Any<CancellationToken>()).Returns(ReauthOutcome.Required);
        Offers(userId, "password", "apple", "email_code");

        var result = await ReauthAsync(userId, null);

        (result.Decision, result.Methods).Should().BeEquivalentTo(
            (DeletionReauthDecision.Required, new[] { "password", "apple", "email_code" }),
            o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task Reauth_WrongEmailCodes_CountTowardsTheSameLimit()
    {
        var userId = Guid.NewGuid();
        _reauth.VerifyAsync(userId, Arg.Any<ReauthProof?>(), Arg.Any<CancellationToken>()).Returns(ReauthOutcome.Failed);
        for (var i = 0; i < VerifyDeletionReauthHandler.MaxFailures; i++)
            await ReauthAsync(userId, new ReauthProof("email_code", Code: "000000"));

        (await ReauthAsync(userId, new ReauthProof("password", "right"))).Decision
            .Should().Be(DeletionReauthDecision.RateLimited);
    }

    // ── Re-authentication code ────────────────────────────────────────────

    [Fact]
    public async Task ReauthCode_NoEmailOnFile_IsNoEmailOnFileAndSendsNothing()
    {
        var userId = Guid.NewGuid();
        Offers(userId, "apple");

        (await SendReauthCodeAsync(userId)).Outcome.Should().Be(DeletionReauthCodeOutcome.NoEmailOnFile);
        await _reauth.DidNotReceiveWithAnyArgs().SendEmailCodeAsync(default, default, default);
    }

    [Fact]
    public async Task ReauthCode_Sent_ReturnsMaskedAddressAndLifetimeInTheRequestLanguage()
    {
        var userId = Guid.NewGuid();
        Offers(userId, "apple", "email_code");
        _reauth.SendEmailCodeAsync(userId, "ar", Arg.Any<CancellationToken>())
            .Returns(new ReauthCodeDelivery("mona@privaterelay.appleid.com", 600));

        var result = await SendReauthCodeAsync(userId, "ar");

        (result.Outcome, result.SentTo, result.ExpiresInSeconds)
            .Should().Be((DeletionReauthCodeOutcome.Sent, "m***@p***.com", 600));
    }

    [Fact]
    public async Task ReauthCode_AddressGoneWhileSending_IsNoEmailOnFile()
    {
        var userId = Guid.NewGuid();
        Offers(userId, "email_code");
        _reauth.SendEmailCodeAsync(userId, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns((ReauthCodeDelivery?)null);

        (await SendReauthCodeAsync(userId)).Outcome.Should().Be(DeletionReauthCodeOutcome.NoEmailOnFile);
    }

    [Fact]
    public async Task ReauthCode_FourthWithinFifteenMinutes_IsRateLimited()
    {
        var userId = Guid.NewGuid();
        Offers(userId, "email_code");
        _reauth.SendEmailCodeAsync(userId, Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new ReauthCodeDelivery("mona@gmail.com", 600));
        for (var i = 0; i < SendDeletionReauthCodeHandler.MaxPerWindow; i++)
            (await SendReauthCodeAsync(userId)).Outcome.Should().Be(DeletionReauthCodeOutcome.Sent);

        var result = await SendReauthCodeAsync(userId);

        (result.Outcome, result.RetryAfterSeconds > 0).Should().Be((DeletionReauthCodeOutcome.RateLimited, true));
        await _reauth.Received(SendDeletionReauthCodeHandler.MaxPerWindow)
            .SendEmailCodeAsync(userId, Arg.Any<string?>(), Arg.Any<CancellationToken>());
        SendDeletionReauthCodeHandler.Window.Should().Be(TimeSpan.FromMinutes(15));
    }

    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
