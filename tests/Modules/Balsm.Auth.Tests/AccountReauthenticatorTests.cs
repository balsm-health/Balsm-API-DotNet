using System.Security.Cryptography;
using System.Text;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Auth.Infrastructure.Services;
using Balsm.Infrastructure.Auth;
using Balsm.SharedKernel.Contracts;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Balsm.Auth.Tests;

/// Re-authentication before account deletion: the proof must match one of the
/// account's own identities; device-only accounts have nothing to prove.
public sealed class AccountReauthenticatorTests : IDisposable
{
    private const string RawNonce = "raw-nonce-1";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AuthDbContext _db;
    private readonly PasswordHasher _hasher = new();
    private readonly IConfiguration _config = new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["Apple:ClientId"] = "health.balsm.app", ["Google:ClientId"] = "web-client" }).Build();
    private readonly Guid _userId = Guid.NewGuid();

    public AccountReauthenticatorTests()
    {
        _connection.Open();
        var services = new ServiceCollection();
        services.AddSingleton<Balsm.SharedKernel.Events.IDomainEventDispatcher, NullDispatcher>();
        services.AddDbContext<AuthDbContext>(o => o.UseSqlite(_connection));
        _db = services.BuildServiceProvider().GetRequiredService<AuthDbContext>();
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private async Task SeedEmailAsync(string? password)
    {
        var identity = UserIdentity.CreateEmail(_userId, "jane@example.test");
        if (password is not null) identity.SetPasswordHash(_hasher.Hash(password));
        _db.UserIdentities.Add(identity);
        await _db.SaveChangesAsync();
    }

    private async Task SeedProviderAsync(string provider, string sub, Guid? userId = null)
    {
        _db.UserIdentities.Add(UserIdentity.Create(userId ?? _userId, provider, sub, null));
        await _db.SaveChangesAsync();
    }

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private AccountReauthenticator Sut(AppleTokenPayload? apple = null, GoogleTokenPayload? google = null) => new(
        _db, _hasher, new FakeAppleValidator(_config, apple), new FakeGoogleValidator(_config, google));

    [Fact]
    public async Task Verify_DeviceOnlyAccount_IsNotRequired()
    {
        (await Sut().VerifyAsync(_userId, null)).Should().Be(ReauthOutcome.NotRequired);
    }

    [Fact]
    public async Task Verify_EmailWithoutPassword_IsNotRequired()
    {
        await SeedEmailAsync(password: null);

        (await Sut().VerifyAsync(_userId, null)).Should().Be(ReauthOutcome.NotRequired);
    }

    [Fact]
    public async Task Verify_NoProof_IsRequired()
    {
        await SeedEmailAsync("correct horse");

        (await Sut().VerifyAsync(_userId, null)).Should().Be(ReauthOutcome.Required);
    }

    [Fact]
    public async Task Verify_EmptyMethod_IsRequired()
    {
        await SeedEmailAsync("correct horse");

        (await Sut().VerifyAsync(_userId, new ReauthProof(" "))).Should().Be(ReauthOutcome.Required);
    }

    [Fact]
    public async Task Verify_RightPassword_IsVerified()
    {
        await SeedEmailAsync("correct horse");

        (await Sut().VerifyAsync(_userId, new ReauthProof("password", Password: "correct horse")))
            .Should().Be(ReauthOutcome.Verified);
    }

    [Fact]
    public async Task Verify_WrongPassword_Fails()
    {
        await SeedEmailAsync("correct horse");

        (await Sut().VerifyAsync(_userId, new ReauthProof("password", Password: "battery")))
            .Should().Be(ReauthOutcome.Failed);
    }

    [Fact]
    public async Task Verify_AppleTokenOfOwnSubWithMatchingNonce_IsVerified()
    {
        await SeedProviderAsync("apple", "a-sub-1");
        var payload = new AppleTokenPayload("a-sub-1", null, false, false, Sha256Hex(RawNonce));

        (await Sut(apple: payload).VerifyAsync(_userId, new ReauthProof("apple", IdToken: "t", Nonce: RawNonce)))
            .Should().Be(ReauthOutcome.Verified);
    }

    [Fact]
    public async Task Verify_AppleNonceMismatch_Fails()
    {
        await SeedProviderAsync("apple", "a-sub-1");
        var payload = new AppleTokenPayload("a-sub-1", null, false, false, Sha256Hex("other"));

        (await Sut(apple: payload).VerifyAsync(_userId, new ReauthProof("apple", IdToken: "t", Nonce: RawNonce)))
            .Should().Be(ReauthOutcome.Failed);
    }

    [Fact]
    public async Task Verify_AppleTokenOfAnotherAccount_Fails()
    {
        await SeedProviderAsync("apple", "a-sub-1");
        await SeedProviderAsync("apple", "a-sub-2", Guid.NewGuid());
        var payload = new AppleTokenPayload("a-sub-2", null, false, false, Sha256Hex(RawNonce));

        (await Sut(apple: payload).VerifyAsync(_userId, new ReauthProof("apple", IdToken: "t", Nonce: RawNonce)))
            .Should().Be(ReauthOutcome.Failed);
    }

    [Fact]
    public async Task Verify_InvalidAppleToken_Fails()
    {
        await SeedProviderAsync("apple", "a-sub-1");

        (await Sut(apple: null).VerifyAsync(_userId, new ReauthProof("apple", IdToken: "t", Nonce: RawNonce)))
            .Should().Be(ReauthOutcome.Failed);
    }

    [Fact]
    public async Task Verify_GoogleTokenOfOwnSub_IsVerified()
    {
        await SeedProviderAsync("google", "g-sub-1");

        (await Sut(google: new GoogleTokenPayload("g-sub-1", null, true))
                .VerifyAsync(_userId, new ReauthProof("google", IdToken: "t")))
            .Should().Be(ReauthOutcome.Verified);
    }

    [Fact]
    public async Task Verify_GoogleTokenOfAnotherSub_Fails()
    {
        await SeedProviderAsync("google", "g-sub-1");

        (await Sut(google: new GoogleTokenPayload("g-sub-9", null, true))
                .VerifyAsync(_userId, new ReauthProof("google", IdToken: "t")))
            .Should().Be(ReauthOutcome.Failed);
    }

    [Fact]
    public async Task Verify_MethodTheAccountDoesNotHave_Fails()
    {
        await SeedEmailAsync("correct horse");

        (await Sut(google: new GoogleTokenPayload("g-sub-1", null, true))
                .VerifyAsync(_userId, new ReauthProof("google", IdToken: "t")))
            .Should().Be(ReauthOutcome.Failed);
    }

    [Fact]
    public async Task Verify_UnknownMethod_Fails()
    {
        await SeedEmailAsync("correct horse");

        (await Sut().VerifyAsync(_userId, new ReauthProof("sms", Password: "x"))).Should().Be(ReauthOutcome.Failed);
    }

    [Fact]
    public void ReauthProof_ToString_LeavesOutSecrets()
    {
        new ReauthProof("password", "pw-secret", "tok-secret", "nonce-secret").ToString()
            .Should().NotContain("secret");
    }

    private sealed class FakeAppleValidator(IConfiguration config, AppleTokenPayload? payload)
        : AppleOidcValidator(config, null!, null!, NullLogger<AppleOidcValidator>.Instance)
    {
        public override Task<AppleTokenPayload?> ValidateAsync(string idToken, CancellationToken ct) => Task.FromResult(payload);
    }

    private sealed class FakeGoogleValidator(IConfiguration config, GoogleTokenPayload? payload)
        : GoogleOidcValidator(config, NullLogger<GoogleOidcValidator>.Instance)
    {
        public override Task<GoogleTokenPayload?> ValidateAsync(string idToken, CancellationToken ct) => Task.FromResult(payload);
    }

    private sealed class NullDispatcher : Balsm.SharedKernel.Events.IDomainEventDispatcher
    {
        public Task DispatchEventsAsync(
            IEnumerable<Balsm.SharedKernel.Events.IDomainEvent> events, CancellationToken ct) => Task.CompletedTask;
    }
}
