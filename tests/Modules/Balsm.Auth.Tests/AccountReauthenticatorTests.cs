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
        new Dictionary<string, string?>
        {
            ["Apple:ClientId"] = "health.balsm.app",
            ["Google:ClientId"] = "web-client",
            ["Otp:HmacSecret"] = "test-otp-hmac-secret",
        }).Build();
    private readonly CapturingCodeMailer _mailer = new();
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

    private async Task SeedProviderAsync(string provider, string sub, Guid? userId = null, string? email = null)
    {
        _db.UserIdentities.Add(UserIdentity.Create(userId ?? _userId, provider, sub, email));
        await _db.SaveChangesAsync();
    }

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private OtpService Otp() => new(_config, NullLogger<OtpService>.Instance);

    private AccountReauthenticator Sut(AppleTokenPayload? apple = null, GoogleTokenPayload? google = null) => new(
        _db, _hasher, new FakeAppleValidator(_config, apple), new FakeGoogleValidator(_config, google),
        Otp(),
        new DevOtpCodePolicy(_config,
            new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Production" },
            NullLogger<DevOtpCodePolicy>.Instance),
        _mailer);

    private static ReauthProof EmailCode(string code) => new("email_code", Code: code);

    private async Task<string> SeedReauthCodeAsync(DateTime? expiresAt = null)
    {
        var (code, hash, _, _, defaultExpiry) = Otp().Generate();
        _db.ReauthChallenges.Add(ReauthChallenge.Create(_userId, hash, expiresAt ?? defaultExpiry));
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return code;
    }

    private static string Wrong(string code) => code == "000000" ? "111111" : "000000";

    [Fact]
    public async Task Verify_DeviceOnlyAccount_IsNotRequired()
    {
        (await Sut().VerifyAsync(_userId, null)).Should().Be(ReauthOutcome.NotRequired);
    }

    [Fact]
    public async Task Verify_EmailWithoutPassword_IsRequired()
    {
        // A code-only email account re-authenticates with an emailed code.
        await SeedEmailAsync(password: null);

        (await Sut().VerifyAsync(_userId, null)).Should().Be(ReauthOutcome.Required);
    }

    // ── Methods offered ──────────────────────────────────────────────────

    [Fact]
    public async Task Methods_DeviceOnly_IsEmpty()
    {
        (await Sut().GetMethodsAsync(_userId)).Should().BeEmpty();
    }

    [Fact]
    public async Task Methods_EmailWithoutPassword_IsEmailCodeOnly()
    {
        await SeedEmailAsync(password: null);

        (await Sut().GetMethodsAsync(_userId)).Should().Equal("email_code");
    }

    [Fact]
    public async Task Methods_EmailWithPassword_IsPasswordAndEmailCode()
    {
        await SeedEmailAsync("correct horse");

        (await Sut().GetMethodsAsync(_userId)).Should().Equal("password", "email_code");
    }

    [Fact]
    public async Task Methods_AppleWithRelaySnapshot_IsAppleAndEmailCode()
    {
        await SeedProviderAsync("apple", "a-sub-1", email: "x1y2@privaterelay.appleid.com");

        (await Sut().GetMethodsAsync(_userId)).Should().Equal("apple", "email_code");
    }

    [Fact]
    public async Task Methods_AppleWithoutEmail_IsAppleOnly()
    {
        await SeedProviderAsync("apple", "a-sub-1");

        (await Sut().GetMethodsAsync(_userId)).Should().Equal("apple");
    }

    [Fact]
    public async Task Methods_EveryIdentity_InFixedOrder()
    {
        await SeedProviderAsync("google", "g-sub-1", email: "jane@gmail.com");
        await SeedProviderAsync("apple", "a-sub-1");
        await SeedEmailAsync("correct horse");

        (await Sut().GetMethodsAsync(_userId)).Should().Equal("password", "apple", "google", "email_code");
    }

    // ── Emailed code ─────────────────────────────────────────────────────

    [Fact]
    public async Task SendCode_NoEmailOnFile_SendsNothing()
    {
        await SeedProviderAsync("apple", "a-sub-1");

        (await Sut().SendEmailCodeAsync(_userId, "en")).Should().BeNull();
        _mailer.Sent.Should().BeEmpty();
        (await _db.ReauthChallenges.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task SendCode_EmailIdentity_SendsToItInTheRequestLanguage()
    {
        await SeedEmailAsync(password: null);

        var delivery = await Sut().SendEmailCodeAsync(_userId, "ar-EG");

        (delivery!.SentTo, delivery.ExpiresInSeconds).Should().Be(("jane@example.test", 600));
        _mailer.Sent.Should().ContainSingle().Which.Should().Match<(string Email, string Code, string Language)>(
            m => m.Email == "jane@example.test" && m.Code.Length == 6 && m.Language == "ar-EG");
    }

    [Fact]
    public async Task SendCode_AppleRelaySnapshot_SendsToTheSnapshot()
    {
        await SeedProviderAsync("apple", "a-sub-1", email: "x1y2@privaterelay.appleid.com");

        (await Sut().SendEmailCodeAsync(_userId, null))!.SentTo.Should().Be("x1y2@privaterelay.appleid.com");
    }

    [Fact]
    public async Task SendCode_StoresOnlyTheHash()
    {
        await SeedEmailAsync(password: null);

        await Sut().SendEmailCodeAsync(_userId, "en");

        var stored = await _db.ReauthChallenges.SingleAsync();
        stored.CodeHash.Should().NotContain(_mailer.Sent[0].Code);
        stored.UserId.Should().Be(_userId);
    }

    [Fact]
    public async Task Verify_RightEmailCode_IsVerifiedOnce()
    {
        await SeedEmailAsync(password: null);
        await Sut().SendEmailCodeAsync(_userId, "en");
        var code = _mailer.Sent[0].Code;

        (await Sut().VerifyAsync(_userId, EmailCode(code))).Should().Be(ReauthOutcome.Verified);
        (await Sut().VerifyAsync(_userId, EmailCode(code))).Should().Be(ReauthOutcome.Failed);
    }

    [Fact]
    public async Task Verify_WrongEmailCode_Fails()
    {
        await SeedEmailAsync(password: null);
        var code = await SeedReauthCodeAsync();

        (await Sut().VerifyAsync(_userId, EmailCode(Wrong(code)))).Should().Be(ReauthOutcome.Failed);
    }

    [Fact]
    public async Task Verify_ExpiredEmailCode_Fails()
    {
        await SeedEmailAsync(password: null);
        var code = await SeedReauthCodeAsync(DateTime.UtcNow.AddSeconds(-1));

        (await Sut().VerifyAsync(_userId, EmailCode(code))).Should().Be(ReauthOutcome.Failed);
    }

    [Fact]
    public async Task Verify_EmailCodeAfterItsTriesAreSpent_Fails()
    {
        await SeedEmailAsync(password: null);
        var code = await SeedReauthCodeAsync();
        for (var i = 0; i < ReauthChallenge.MaxAttempts; i++)
            await Sut().VerifyAsync(_userId, EmailCode(Wrong(code)));

        (await Sut().VerifyAsync(_userId, EmailCode(code))).Should().Be(ReauthOutcome.Failed);
    }

    [Fact]
    public async Task Verify_EarlierEmailCodeAfterANewOne_Fails()
    {
        await SeedEmailAsync(password: null);
        await Sut().SendEmailCodeAsync(_userId, "en");
        await Sut().SendEmailCodeAsync(_userId, "en");
        var (first, second) = (_mailer.Sent[0].Code, _mailer.Sent[1].Code);
        if (first == second) return; // one in a million: the same code twice proves nothing here

        (await Sut().VerifyAsync(_userId, EmailCode(first))).Should().Be(ReauthOutcome.Failed);
        (await Sut().VerifyAsync(_userId, EmailCode(second))).Should().Be(ReauthOutcome.Verified);
    }

    [Fact]
    public async Task Verify_EmailCodeWithoutOneSent_Fails()
    {
        await SeedEmailAsync(password: null);

        (await Sut().VerifyAsync(_userId, EmailCode("123456"))).Should().Be(ReauthOutcome.Failed);
    }

    [Fact]
    public async Task Verify_EmailCodeOfAnotherAccount_Fails()
    {
        await SeedEmailAsync(password: null);
        var (code, hash, _, _, expiresAt) = Otp().Generate();
        _db.ReauthChallenges.Add(ReauthChallenge.Create(Guid.NewGuid(), hash, expiresAt));
        await _db.SaveChangesAsync();

        (await Sut().VerifyAsync(_userId, EmailCode(code))).Should().Be(ReauthOutcome.Failed);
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
        new ReauthProof("password", "pw-secret", "tok-secret", "nonce-secret", "code-secret").ToString()
            .Should().NotContain("secret");
    }

    [Fact]
    public void ReauthCodeDelivery_ToString_LeavesOutTheAddress()
    {
        new ReauthCodeDelivery("jane@example.test", 600).ToString().Should().NotContain("jane");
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

    private sealed class CapturingCodeMailer : IReauthCodeMailer
    {
        public List<(string Email, string Code, string Language)> Sent { get; } = [];

        public Task SendAsync(string email, string code, string? language, CancellationToken ct)
        {
            Sent.Add((email, code, language ?? string.Empty));
            return Task.CompletedTask;
        }
    }

    private sealed class NullDispatcher : Balsm.SharedKernel.Events.IDomainEventDispatcher
    {
        public Task DispatchEventsAsync(
            IEnumerable<Balsm.SharedKernel.Events.IDomainEvent> events, CancellationToken ct) => Task.CompletedTask;
    }
}
