using System.Security.Cryptography;
using System.Text;
using Balsm.Auth.Application.Commands;
using Balsm.Auth.Domain;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Auth.Infrastructure.Handlers;
using Balsm.Infrastructure.Audit;
using Balsm.Infrastructure.Auth;
using Balsm.Infrastructure.Encryption;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Balsm.Auth.Tests;

/// Connecting and disconnecting Apple/Google: keyed on `sub`, never merging
/// accounts, never removing the last sign-in method.
public sealed class AccountIdentityHandlerTests : IDisposable
{
    private const string RawNonce = "n-1";
    private static readonly Guid UserId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherUserId = Guid.Parse("00000000-0000-0000-0000-000000000002");

    private readonly SqliteConnection _connection;
    private readonly AuthDbContext _db;
    private readonly IConfiguration _config;
    private readonly AppleRefreshTokenCipher _cipher;
    private readonly FakeAppleTokenClient _appleTokens = new();
    private IAuditLogWriter _audit = new RecordingAuditLogWriter();

    public AccountIdentityHandlerTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        var services = new ServiceCollection();
        services.AddSingleton<Balsm.SharedKernel.Events.IDomainEventDispatcher, NullDispatcher>();
        services.AddDbContext<AuthDbContext>(o => o.UseSqlite(_connection));
        _db = services.BuildServiceProvider().GetRequiredService<AuthDbContext>();
        _db.Database.EnsureCreated();

        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Google:ClientId"] = "test.apps.googleusercontent.com",
            ["Apple:ClientId"] = "health.balsm.app",
            ["DobEncryption:Key"] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()),
        }).Build();
        _cipher = new AppleRefreshTokenCipher(_config);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    // ── List ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task List_EmailAndGoogle_ReturnsBothAndBothAreDisconnectable()
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"),
            UserIdentity.Create(UserId, "google", "g-1", "jane@gmail.test"));

        var list = await Handler().Handle(new ListAccountIdentitiesQuery(UserId), CancellationToken.None);

        list.Select(i => (i.Provider, i.CanDisconnect)).Should()
            .BeEquivalentTo([("email", true), ("google", true)]);
    }

    [Fact]
    public async Task List_OnlyEmail_EmailIsNotDisconnectable()
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"));

        var list = await Handler().Handle(new ListAccountIdentitiesQuery(UserId), CancellationToken.None);

        list.Should().ContainSingle().Which.CanDisconnect.Should().BeFalse();
    }

    [Fact]
    public async Task List_OnlyApple_AppleIsNotDisconnectable()
    {
        await SeedAsync(UserIdentity.Create(UserId, "apple", "a-1", null));

        var list = await Handler().Handle(new ListAccountIdentitiesQuery(UserId), CancellationToken.None);

        list.Should().ContainSingle().Which.CanDisconnect.Should().BeFalse();
    }

    // ── Link Google ───────────────────────────────────────────────────────

    [Fact]
    public async Task LinkGoogle_NewSub_CreatesIdentityForUser()
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"));

        var result = await Handler(google: new("g-1", "Jane@Gmail.test", true))
            .Handle(new LinkGoogleIdentityCommand(UserId, "t"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        var identity = await _db.UserIdentities.AsNoTracking().SingleAsync(i => i.Provider == "google");
        (identity.UserId, identity.ProviderSubject, identity.EmailNormalized, identity.EmailConfirmedAt.HasValue)
            .Should().Be((UserId, "g-1", "jane@gmail.test", true));
    }

    [Fact]
    public async Task LinkGoogle_SameSubAlreadyLinked_IsIdempotent()
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"),
            UserIdentity.Create(UserId, "google", "g-1", null));

        var result = await Handler(google: new("g-1", null, false))
            .Handle(new LinkGoogleIdentityCommand(UserId, "t"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        (await _db.UserIdentities.CountAsync(i => i.Provider == "google")).Should().Be(1);
    }

    [Fact]
    public async Task LinkGoogle_SubOwnedByAnotherAccount_ReturnsIdentityInUse()
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"),
            UserIdentity.Create(OtherUserId, "google", "g-1", null));

        var result = await Handler(google: new("g-1", null, false))
            .Handle(new LinkGoogleIdentityCommand(UserId, "t"), CancellationToken.None);

        result.Error.Should().Be(AuthErrors.IdentityInUse);
        (await _db.UserIdentities.SingleAsync(i => i.Provider == "google")).UserId.Should().Be(OtherUserId);
    }

    [Fact]
    public async Task LinkGoogle_UserHasDifferentGoogleSub_ReturnsProviderAlreadyLinked()
    {
        await SeedAsync(UserIdentity.Create(UserId, "google", "g-old", null));

        var result = await Handler(google: new("g-new", null, false))
            .Handle(new LinkGoogleIdentityCommand(UserId, "t"), CancellationToken.None);

        result.Error.Should().Be(AuthErrors.ProviderAlreadyLinked);
        (await _db.UserIdentities.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task LinkGoogle_InvalidToken_ReturnsInvalidProviderToken()
    {
        var result = await Handler(google: null).Handle(new LinkGoogleIdentityCommand(UserId, "t"), CancellationToken.None);

        result.Error.Should().Be(AuthErrors.InvalidProviderToken);
    }

    [Fact]
    public async Task LinkGoogle_NotConfigured_ThrowsUnavailable()
    {
        var unconfigured = new ConfigurationBuilder().Build();
        var handler = new AccountIdentityHandler(_db, new FakeGoogleValidator(unconfigured, null),
            new FakeAppleValidator(unconfigured, null), _appleTokens, _cipher,
            new RecordingAuditLogWriter(), NullLogger<AccountIdentityHandler>.Instance);

        var act = () => handler.Handle(new LinkGoogleIdentityCommand(UserId, "t"), CancellationToken.None);

        await act.Should().ThrowAsync<SocialSignInUnavailableException>();
    }

    // ── Link Apple ────────────────────────────────────────────────────────

    [Fact]
    public async Task LinkApple_NewSub_StoresEncryptedRefreshTokenAndConsent()
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"));
        _appleTokens.ExchangeResult = "r-1";

        var result = await Handler(apple: ApplePayload("a-1"))
            .Handle(new LinkAppleIdentityCommand(UserId, "t", "code-1", RawNonce), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        var identity = await _db.UserIdentities.AsNoTracking().SingleAsync(i => i.Provider == "apple");
        _cipher.Decrypt(identity.AppleRefreshTokenCiphertext!).Should().Be("r-1");
        identity.AppleConsentAt.Should().NotBeNull();
    }

    [Fact]
    public async Task LinkApple_NonceMismatch_ReturnsInvalidProviderTokenAndLinksNothing()
    {
        var result = await Handler(apple: ApplePayload("a-1"))
            .Handle(new LinkAppleIdentityCommand(UserId, "t", "code-1", "wrong"), CancellationToken.None);

        result.Error.Should().Be(AuthErrors.InvalidProviderToken);
        (await _db.UserIdentities.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task LinkApple_SubOwnedByAnotherAccount_ReturnsIdentityInUse()
    {
        await SeedAsync(UserIdentity.Create(OtherUserId, "apple", "a-1", null));

        var result = await Handler(apple: ApplePayload("a-1"))
            .Handle(new LinkAppleIdentityCommand(UserId, "t", null, RawNonce), CancellationToken.None);

        result.Error.Should().Be(AuthErrors.IdentityInUse);
    }

    // ── Unlink ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Unlink_GoogleWithEmailLeft_RemovesGoogle()
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"),
            UserIdentity.Create(UserId, "google", "g-1", null));

        var result = await Handler().Handle(new UnlinkIdentityCommand(UserId, "google"), CancellationToken.None);

        result.Value!.Select(i => i.Provider).Should().Equal("email");
        (await _db.UserIdentities.AnyAsync(i => i.Provider == "google")).Should().BeFalse();
    }

    [Fact]
    public async Task LinkGoogle_NewSub_AuditsConnectWithoutAddressOrSubject()
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"));

        await Handler(google: new("g-aud-1", "jane@gmail.test", true))
            .Handle(new LinkGoogleIdentityCommand(UserId, "t"), CancellationToken.None);

        var row = ((RecordingAuditLogWriter)_audit).Rows.Should().ContainSingle().Subject;
        (row.Module, row.Action, row.TargetId, row.DetailsJson).Should().Be(
            ("Auth", "Identity.Connected", UserId.ToString(), """{"provider":"google","outcome":"success"}"""));
        string.Join('|', row.Actor, row.DetailsJson).Should().NotContainAny("jane@gmail.test", "g-aud-1");
    }

    [Fact]
    public async Task Unlink_GoogleWithEmailLeft_AuditsDisconnect()
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"),
            UserIdentity.Create(UserId, "google", "g-1", null));

        await Handler().Handle(new UnlinkIdentityCommand(UserId, "google"), CancellationToken.None);

        var row = ((RecordingAuditLogWriter)_audit).Rows.Should().ContainSingle().Subject;
        (row.Action, row.TargetId, row.DetailsJson).Should().Be(
            ("Identity.Disconnected", UserId.ToString(), """{"provider":"google","outcome":"success"}"""));
    }

    [Fact]
    public async Task Unlink_AuditWriteFails_StillDisconnects()
    {
        _audit = new ThrowingAuditLogWriter();
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"),
            UserIdentity.Create(UserId, "google", "g-1", null));

        var result = await Handler().Handle(new UnlinkIdentityCommand(UserId, "google"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
    }

    private sealed class ThrowingAuditLogWriter : IAuditLogWriter
    {
        public Task WriteAsync(AuditLog row, CancellationToken ct = default) =>
            throw new InvalidOperationException("audit store down");
    }

    [Fact]
    public async Task Unlink_LastMethod_ReturnsLastSignInMethod()
    {
        await SeedAsync(UserIdentity.Create(UserId, "google", "g-1", null));

        var result = await Handler().Handle(new UnlinkIdentityCommand(UserId, "google"), CancellationToken.None);

        result.Error.Should().Be(AuthErrors.LastSignInMethod);
        (await _db.UserIdentities.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Unlink_NotLinked_ReturnsIdentityNotLinked()
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"));

        var result = await Handler().Handle(new UnlinkIdentityCommand(UserId, "apple"), CancellationToken.None);

        result.Error.Should().Be(AuthErrors.IdentityNotLinked);
    }

    [Fact]
    public async Task Unlink_EmailWithGoogleLeft_RemovesEmailIdentity()
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"),
            UserIdentity.Create(UserId, "google", "g-1", null));

        var result = await Handler().Handle(new UnlinkIdentityCommand(UserId, "email"), CancellationToken.None);

        result.Value!.Select(i => (i.Provider, i.CanDisconnect)).Should().Equal(("google", false));
        (await _db.UserIdentities.AnyAsync(i => i.Provider == "email")).Should().BeFalse();
    }

    [Fact]
    public async Task Unlink_OnlyEmail_ReturnsLastSignInMethod()
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"));

        var result = await Handler().Handle(new UnlinkIdentityCommand(UserId, "email"), CancellationToken.None);

        result.Error.Should().Be(AuthErrors.LastSignInMethod);
        (await _db.UserIdentities.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Unlink_UnknownProvider_ReturnsIdentityNotLinked()
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"),
            UserIdentity.Create(UserId, "google", "g-1", null));

        var result = await Handler().Handle(new UnlinkIdentityCommand(UserId, "facebook"), CancellationToken.None);

        result.Error.Should().Be(AuthErrors.IdentityNotLinked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unlink_Apple_RevokesStoredTokenThenRemovesIdentityEvenIfAppleFails(bool appleFails)
    {
        var apple = UserIdentity.Create(UserId, "apple", "a-1", null);
        apple.SetAppleRefreshToken(_cipher.Encrypt("r-1"));
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"), apple);
        _appleTokens.RevokeThrows = appleFails;

        var result = await Handler().Handle(new UnlinkIdentityCommand(UserId, "apple"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _appleTokens.Revoked.Should().Equal("r-1");
        (await _db.UserIdentities.AnyAsync(i => i.Provider == "apple")).Should().BeFalse();
    }

    // ── Races ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Database_SecondGoogleIdentityForSameUser_IsRejected()
    {
        await SeedAsync(UserIdentity.Create(UserId, "google", "g-1", null));
        _db.UserIdentities.Add(UserIdentity.Create(UserId, "google", "g-2", null));

        var act = () => _db.SaveChangesAsync();

        await act.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task Unlink_ReadsAndDeletesIdentitiesInsideOneTransaction()
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"),
            UserIdentity.Create(UserId, "google", "g-1", null));
        var recorder = new CommandRecorder();
        using var db = Context(recorder);

        var result = await Handler(db).Handle(new UnlinkIdentityCommand(UserId, "google"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        var unlinkCommands = recorder.Commands
            .TakeWhile(c => !c.Sql.TrimStart().StartsWith("DELETE", StringComparison.OrdinalIgnoreCase))
            .Append(recorder.Commands.First(c => c.Sql.TrimStart().StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        unlinkCommands.Should().NotBeEmpty().And.OnlyContain(c => c.InTransaction);
    }

    [Theory]
    [InlineData("other", "IdentityInUse")]
    [InlineData("self-other-sub", "ProviderAlreadyLinked")]
    [InlineData("self-same-sub", null)]
    public async Task LinkGoogle_LosesRaceToUniqueIndex_MapsToConflictOrSuccess(string winner, string? expectedCode)
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"));
        var racer = winner switch
        {
            "other" => UserIdentity.Create(OtherUserId, "google", "g-1", null),
            "self-other-sub" => UserIdentity.Create(UserId, "google", "g-2", null),
            _ => UserIdentity.Create(UserId, "google", "g-1", null),
        };
        using var db = Context(new RaceInserter(_connection, racer));

        var result = await Handler(db, google: new("g-1", null, false))
            .Handle(new LinkGoogleIdentityCommand(UserId, "t"), CancellationToken.None);

        if (expectedCode is null) result.IsSuccess.Should().BeTrue();
        else result.Error!.Code.Should().Be(expectedCode);
    }

    private AuthDbContext Context(Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor interceptor)
    {
        var services = new ServiceCollection();
        services.AddSingleton<Balsm.SharedKernel.Events.IDomainEventDispatcher, NullDispatcher>();
        services.AddDbContext<AuthDbContext>(o => o.UseSqlite(_connection).AddInterceptors(interceptor));
        return services.BuildServiceProvider().GetRequiredService<AuthDbContext>();
    }

    private AccountIdentityHandler Handler(AuthDbContext db, GoogleTokenPayload? google = null) => new(
        db, new FakeGoogleValidator(_config, google), new FakeAppleValidator(_config, null), _appleTokens, _cipher,
        _audit, NullLogger<AccountIdentityHandler>.Instance);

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

    /// Inserts a competing identity just before the handler's own save, as a
    /// concurrent request would, so the save hits the unique index.
    private sealed class RaceInserter(SqliteConnection connection, UserIdentity racer)
        : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private bool _done;

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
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
            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private async Task SeedAsync(params UserIdentity[] identities)
    {
        _db.UserIdentities.AddRange(identities);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private static AppleTokenPayload ApplePayload(string sub) =>
        new(sub, null, false, false,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(RawNonce))).ToLowerInvariant());

    private AccountIdentityHandler Handler(GoogleTokenPayload? google = null, AppleTokenPayload? apple = null) => new(
        _db, new FakeGoogleValidator(_config, google), new FakeAppleValidator(_config, apple), _appleTokens, _cipher,
        _audit, NullLogger<AccountIdentityHandler>.Instance);

    private sealed class FakeGoogleValidator(IConfiguration config, GoogleTokenPayload? payload)
        : GoogleOidcValidator(config, NullLogger<GoogleOidcValidator>.Instance)
    {
        public override Task<GoogleTokenPayload?> ValidateAsync(string idToken, CancellationToken ct) =>
            Task.FromResult(payload);
    }

    private sealed class FakeAppleValidator(IConfiguration config, AppleTokenPayload? payload)
        : AppleOidcValidator(config, null!, null!, NullLogger<AppleOidcValidator>.Instance)
    {
        public override Task<AppleTokenPayload?> ValidateAsync(string idToken, CancellationToken ct) =>
            Task.FromResult(payload);
    }

    private sealed class FakeAppleTokenClient()
        : AppleTokenClient(null!, new ConfigurationBuilder().Build(), NullLogger<AppleTokenClient>.Instance)
    {
        public string? ExchangeResult { get; set; }
        public bool RevokeThrows { get; set; }
        public List<string> Revoked { get; } = [];

        public override bool IsConfigured => true;

        public override Task<AppleCodeExchange?> ExchangeCodeAsync(string authorizationCode, CancellationToken ct) =>
            Task.FromResult(ExchangeResult is null ? null : new AppleCodeExchange(ExchangeResult, null));

        public override Task<AppleRevokeOutcome> RevokeAsync(string refreshToken, CancellationToken ct)
        {
            Revoked.Add(refreshToken);
            if (RevokeThrows) throw new HttpRequestException("apple down");
            return Task.FromResult(AppleRevokeOutcome.Revoked);
        }
    }

    private sealed class NullDispatcher : Balsm.SharedKernel.Events.IDomainEventDispatcher
    {
        public Task DispatchEventsAsync(
            IEnumerable<Balsm.SharedKernel.Events.IDomainEvent> events, CancellationToken ct) => Task.CompletedTask;
    }
}
