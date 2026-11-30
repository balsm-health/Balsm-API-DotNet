using System.Security.Cryptography;
using System.Text;
using Balsm.Auth.Application.Commands;
using Balsm.Auth.Domain;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Auth.Infrastructure.Handlers;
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
    public async Task List_EmailAndGoogle_ReturnsBothAndOnlySocialIsDisconnectable()
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"),
            UserIdentity.Create(UserId, "google", "g-1", "jane@gmail.test"));

        var list = await Handler().Handle(new ListAccountIdentitiesQuery(UserId), CancellationToken.None);

        list.Select(i => (i.Provider, i.CanDisconnect)).Should()
            .BeEquivalentTo([("email", false), ("google", true)]);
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
    public async Task LinkGoogle_InvalidToken_ThrowsUnauthorized()
    {
        var act = () => Handler(google: null).Handle(new LinkGoogleIdentityCommand(UserId, "t"), CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task LinkGoogle_NotConfigured_ThrowsUnavailable()
    {
        var unconfigured = new ConfigurationBuilder().Build();
        var handler = new AccountIdentityHandler(_db, new FakeGoogleValidator(unconfigured, null),
            new FakeAppleValidator(unconfigured, null), _appleTokens, _cipher,
            NullLogger<AccountIdentityHandler>.Instance);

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
    public async Task LinkApple_NonceMismatch_ThrowsUnauthorizedAndLinksNothing()
    {
        var act = () => Handler(apple: ApplePayload("a-1"))
            .Handle(new LinkAppleIdentityCommand(UserId, "t", "code-1", "wrong"), CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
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
    public async Task Unlink_EmailProvider_ReturnsIdentityNotLinked()
    {
        await SeedAsync(UserIdentity.CreateEmail(UserId, "jane@example.test"),
            UserIdentity.Create(UserId, "google", "g-1", null));

        var result = await Handler().Handle(new UnlinkIdentityCommand(UserId, "email"), CancellationToken.None);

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
        NullLogger<AccountIdentityHandler>.Instance);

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

        public override Task<string?> ExchangeCodeAsync(string authorizationCode, CancellationToken ct) =>
            Task.FromResult(ExchangeResult);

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
