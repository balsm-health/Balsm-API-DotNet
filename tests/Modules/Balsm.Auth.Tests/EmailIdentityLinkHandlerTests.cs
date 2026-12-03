using Balsm.Auth.Application.Commands;
using Balsm.Auth.Domain;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Auth.Infrastructure.Handlers;
using Balsm.Infrastructure.Auth;
using Balsm.Infrastructure.RateLimit;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Balsm.Auth.Tests;

/// Adding email + password to an account that signs in with Apple or Google:
/// a code proves the mailbox, then the email identity is created on the
/// signed-in account. A mailbox already on another account is refused, never
/// merged; Gmail spellings of one mailbox count as one.
public sealed class EmailIdentityLinkHandlerTests : IDisposable
{
    private static readonly Guid UserId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherUserId = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private const string Password = "correct horse";

    private readonly SqliteConnection _connection;
    private readonly AuthDbContext _db;
    private readonly IConfiguration _config;
    private readonly OtpRateLimitPolicies _rateLimits;

    public EmailIdentityLinkHandlerTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        var services = new ServiceCollection();
        services.AddSingleton<Balsm.SharedKernel.Events.IDomainEventDispatcher, NullDispatcher>();
        services.AddDbContext<AuthDbContext>(o => o.UseSqlite(_connection));
        services.AddMemoryCache();
        var sp = services.BuildServiceProvider();
        _db = sp.GetRequiredService<AuthDbContext>();
        _db.Database.EnsureCreated();

        _rateLimits = new OtpRateLimitPolicies(
            new InMemoryRateLimitStore(sp.GetRequiredService<IMemoryCache>()),
            NullLogger<OtpRateLimitPolicies>.Instance);

        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Otp:HmacSecret"] = "test-otp-hmac-secret",
        }).Build();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    // ── Start ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Start_NewEmail_IssuesACodeWithoutASignInLink()
    {
        await SeedAsync(UserIdentity.Create(UserId, "apple", "a-1", null));

        var result = await Handler().Handle(Start(" Jane@Example.test "), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(600);
        var challenge = await _db.OtpChallenges.AsNoTracking().SingleAsync();
        challenge.EmailNormalized.Should().Be("jane@example.test");
        challenge.LinkTokenHash.Should().BeNull("a sign-in link would sign in or create an account, not add a method");
    }

    [Fact]
    public async Task Start_GmailSpellingOfAnotherAccountsEmail_ReturnsEmailInUse()
    {
        await SeedAsync(UserIdentity.Create(UserId, "apple", "a-1", null),
            UserIdentity.CreateEmail(OtherUserId, "jane.doe@gmail.com"));

        var result = await Handler().Handle(Start("JaneDoe+balsm@googlemail.com"), CancellationToken.None);

        result.Error.Should().Be(AuthErrors.EmailInUse);
        (await _db.OtpChallenges.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Start_UserAlreadyHasEmailIdentity_ReturnsProviderAlreadyLinked()
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"));

        var result = await Handler().Handle(Start("other@example.test"), CancellationToken.None);

        result.Error.Should().Be(AuthErrors.ProviderAlreadyLinked);
        (await _db.OtpChallenges.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-an-email")]
    [InlineData("a@")]
    public async Task Start_MalformedEmail_ReturnsInvalidEmail(string email)
    {
        var result = await Handler().Handle(Start(email), CancellationToken.None);

        result.Error.Should().Be(AuthErrors.InvalidEmail);
    }

    [Fact]
    public async Task Start_OverTheMailboxBudget_ThrowsRateLimit()
    {
        await SeedAsync(UserIdentity.Create(UserId, "apple", "a-1", null));
        for (var i = 0; i < 3; i++) await Handler().Handle(Start("jane@example.test"), CancellationToken.None);

        var act = () => Handler().Handle(Start("jane@example.test"), CancellationToken.None);

        await act.Should().ThrowAsync<OtpRateLimitException>();
    }

    // ── Complete ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Complete_RightCode_CreatesConfirmedEmailIdentityWithPassword()
    {
        await SeedAsync(UserIdentity.Create(UserId, "apple", "a-1", null));
        var code = await SeedChallengeAsync("jane@example.test");

        var result = await Handler().Handle(Complete("Jane@Example.test", code), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Select(i => (i.Provider, i.Email, i.CanDisconnect)).Should()
            .Equal(("email", "jane@example.test", true), ("apple", null, true));
        var identity = await _db.UserIdentities.AsNoTracking().SingleAsync(i => i.Provider == "email");
        identity.UserId.Should().Be(UserId);
        identity.ProviderSubject.Should().Be(identity.Id.ToString(), "email identities are keyed on their own id");
        identity.EmailConfirmedAt.Should().NotBeNull();
        new PasswordHasher().Verify(Password, identity.PasswordHash!).Should().BeTrue();
        (await _db.OtpChallenges.AsNoTracking().SingleAsync()).ConsumedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Complete_WrongCode_ReturnsInvalidCodeAndCreatesNothing()
    {
        await SeedAsync(UserIdentity.Create(UserId, "apple", "a-1", null));
        var code = await SeedChallengeAsync("jane@example.test");

        var result = await Handler().Handle(Complete("jane@example.test", Wrong(code)), CancellationToken.None);

        result.Error.Should().Be(AuthErrors.InvalidCode);
        (await _db.UserIdentities.AnyAsync(i => i.Provider == "email")).Should().BeFalse();
    }

    [Fact]
    public async Task Complete_AfterFiveWrongCodes_RightCodeIsRefused()
    {
        await SeedAsync(UserIdentity.Create(UserId, "apple", "a-1", null));
        var code = await SeedChallengeAsync("jane@example.test");
        for (var i = 0; i < OtpChallenge.MaxAttempts; i++)
            await Handler().Handle(Complete("jane@example.test", Wrong(code)), CancellationToken.None);

        var act = () => Handler().Handle(Complete("jane@example.test", code), CancellationToken.None);

        await act.Should().ThrowAsync<AccountLockedException>();
        (await _db.UserIdentities.AnyAsync(i => i.Provider == "email")).Should().BeFalse();
    }

    [Fact]
    public async Task Complete_ShortPassword_ReturnsWeakPasswordWithoutSpendingATry()
    {
        await SeedAsync(UserIdentity.Create(UserId, "apple", "a-1", null));
        var code = await SeedChallengeAsync("jane@example.test");

        var result = await Handler().Handle(Complete("jane@example.test", code, "short"), CancellationToken.None);

        result.Error.Should().Be(AuthErrors.WeakPassword);
        (await _db.OtpChallenges.AsNoTracking().SingleAsync()).Attempts.Should().Be(0);
    }

    [Fact]
    public async Task Complete_MailboxTakenByAnotherAccountMeanwhile_ReturnsEmailInUse()
    {
        await SeedAsync(UserIdentity.Create(UserId, "apple", "a-1", null));
        var code = await SeedChallengeAsync("jane.doe@gmail.com");
        await SeedAsync(UserIdentity.CreateEmail(OtherUserId, "janedoe@gmail.com"));

        var result = await Handler().Handle(Complete("jane.doe@gmail.com", code), CancellationToken.None);

        result.Error.Should().Be(AuthErrors.EmailInUse);
        (await _db.UserIdentities.CountAsync(i => i.UserId == UserId)).Should().Be(1);
    }

    [Fact]
    public async Task Complete_UserAlreadyHasEmailIdentity_ReturnsProviderAlreadyLinked()
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "first@example.test"));
        var code = await SeedChallengeAsync("second@example.test");

        var result = await Handler().Handle(Complete("second@example.test", code), CancellationToken.None);

        result.Error.Should().Be(AuthErrors.ProviderAlreadyLinked);
    }

    [Fact]
    public async Task Complete_MailboxTakenAfterTheCodeIsChecked_ReturnsEmailInUse()
    {
        await SeedAsync(UserIdentity.Create(UserId, "apple", "a-1", null));
        var code = await SeedChallengeAsync("jane@example.test");
        using var db = Context(new RaceInserter(_connection, UserIdentity.CreateEmail(OtherUserId, "jane@example.test")));

        var result = await Handler(db).Handle(Complete("jane@example.test", code), CancellationToken.None);

        result.Error.Should().Be(AuthErrors.EmailInUse);
        (await _db.UserIdentities.AsNoTracking().SingleAsync(i => i.Provider == "email")).UserId.Should().Be(OtherUserId);
    }

    [Fact]
    public async Task Complete_ReadsAndWritesIdentitiesInsideOneTransaction()
    {
        await SeedAsync(UserIdentity.Create(UserId, "apple", "a-1", null));
        var code = await SeedChallengeAsync("jane@example.test");
        var recorder = new CommandRecorder();
        using var db = Context(recorder);

        var result = await Handler(db).Handle(Complete("jane@example.test", code), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        // The re-check that guards the write and the write itself share one
        // transaction (row lock on Postgres), so two completes cannot both pass.
        var insert = recorder.Commands.FindIndex(c => c.Sql.Contains("INSERT", StringComparison.OrdinalIgnoreCase));
        insert.Should().BeGreaterThan(0);
        recorder.Commands[insert - 1].InTransaction.Should().BeTrue();
        recorder.Commands[insert].InTransaction.Should().BeTrue();
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static StartEmailIdentityCommand Start(string email) => new(UserId, email, "1.1.1.1", "en");

    private static CompleteEmailIdentityCommand Complete(string email, string code, string password = Password) =>
        new(UserId, email, code, password);

    private static string Wrong(string code) => code == "000000" ? "111111" : "000000";

    private EmailIdentityLinkHandler Handler(AuthDbContext? db = null) => new(
        db ?? _db,
        new OtpService(_config, NullLogger<OtpService>.Instance),
        new DevOtpCodePolicy(_config,
            new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Production" },
            NullLogger<DevOtpCodePolicy>.Instance),
        _rateLimits,
        new PasswordHasher());

    private async Task SeedAsync(params UserIdentity[] identities)
    {
        _db.UserIdentities.AddRange(identities);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private async Task<string> SeedChallengeAsync(string email)
    {
        var (code, hash, _, _, expiresAt) = new OtpService(_config, NullLogger<OtpService>.Instance).Generate();
        _db.OtpChallenges.Add(OtpChallenge.Create(email, hash, expiresAt));
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return code;
    }

    private AuthDbContext Context(Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor interceptor)
    {
        var services = new ServiceCollection();
        services.AddSingleton<Balsm.SharedKernel.Events.IDomainEventDispatcher, NullDispatcher>();
        services.AddDbContext<AuthDbContext>(o => o.UseSqlite(_connection).AddInterceptors(interceptor));
        return services.BuildServiceProvider().GetRequiredService<AuthDbContext>();
    }

    /// Records every command touching user_identities and whether a transaction was open.
    private sealed class CommandRecorder : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public List<(string Sql, bool InTransaction)> Commands { get; } = [];

        private void Record(System.Data.Common.DbCommand command)
        {
            if (command.CommandText.Contains("user_identities", StringComparison.Ordinal))
                Commands.Add((command.CommandText, command.Transaction is not null));
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// Inserts a competing identity as the write transaction opens, after the
    /// code has been checked, as a concurrent request would.
    private sealed class RaceInserter(SqliteConnection connection, UserIdentity racer)
        : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        private bool _done;

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbTransaction>> TransactionStartingAsync(
            System.Data.Common.DbConnection conn, Microsoft.EntityFrameworkCore.Diagnostics.TransactionStartingEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbTransaction> result, CancellationToken cancellationToken = default)
        {
            if (!_done)
            {
                _done = true;
                var services = new ServiceCollection();
                services.AddSingleton<Balsm.SharedKernel.Events.IDomainEventDispatcher, NullDispatcher>();
                services.AddDbContext<AuthDbContext>(o => o.UseSqlite(connection));
                using var other = services.BuildServiceProvider().GetRequiredService<AuthDbContext>();
                other.UserIdentities.Add(racer);
                await other.SaveChangesAsync(cancellationToken);
            }
            return await base.TransactionStartingAsync(conn, eventData, result, cancellationToken);
        }
    }

    private sealed class NullDispatcher : Balsm.SharedKernel.Events.IDomainEventDispatcher
    {
        public Task DispatchEventsAsync(
            IEnumerable<Balsm.SharedKernel.Events.IDomainEvent> events, CancellationToken ct) => Task.CompletedTask;
    }
}
