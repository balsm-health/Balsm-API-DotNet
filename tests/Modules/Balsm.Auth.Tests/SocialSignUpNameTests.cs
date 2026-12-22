using System.Security.Cryptography;
using System.Text;
using Balsm.Account.Domain.Entities;
using Balsm.Account.Infrastructure.Data;
using Balsm.Account.Infrastructure.Services;
using Balsm.Auth.Application.Commands;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Auth.Infrastructure.Handlers;
using Balsm.Geofence.Domain;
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

/// The name Apple or Google gives at sign-up lands on the new account's
/// profile. Apple sends it only on the first authorization, so the app passes
/// it along; Google's comes from the ID token. A name already on the profile
/// is never replaced.
public sealed class SocialSignUpNameTests : IDisposable
{
    private const string RawNonce = "n-1";
    private static readonly Guid TestDeviceId = Guid.Parse("00000000-0000-0000-0000-000000000011");

    private readonly SqliteConnection _connection;
    private readonly SqliteConnection _accountConnection;
    private readonly AuthDbContext _db;
    private readonly AccountDbContext _accountDb;
    private readonly IConfiguration _config;

    public SocialSignUpNameTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _accountConnection = new SqliteConnection("Data Source=:memory:");
        _accountConnection.Open();
        var services = new ServiceCollection();
        services.AddSingleton<Balsm.SharedKernel.Events.IDomainEventDispatcher, NullDispatcher>();
        services.AddDbContext<AuthDbContext>(o => o.UseSqlite(_connection));
        services.AddDbContext<AccountDbContext>(o => o.UseSqlite(_accountConnection));
        var sp = services.BuildServiceProvider();
        _db = sp.GetRequiredService<AuthDbContext>();
        _db.Database.EnsureCreated();
        _accountDb = sp.GetRequiredService<AccountDbContext>();
        _accountDb.Database.EnsureCreated();

        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Secret"] = "test-secret-at-least-32-bytes-long!!",
            ["Otp:HmacSecret"] = "test-otp-hmac-secret",
            ["Google:ClientId"] = "test-google-client",
            ["Apple:ClientId"] = "health.balsm.app",
            ["DobEncryption:Key"] = Convert.ToBase64String(new byte[32]),
        }).Build();
    }

    public void Dispose()
    {
        _db.Dispose();
        _accountDb.Dispose();
        _connection.Dispose();
        _accountConnection.Dispose();
    }

    // ── Domain ────────────────────────────────────────────────────────────

    [Fact]
    public void SeedName_EmptyProfile_SetsTrimmedNameAndDisplayName()
    {
        var account = UserAccount.Create("EG", "en");

        account.SeedName(" Mona ", " Hassan ");

        (account.FirstName, account.LastName, account.DisplayName).Should().Be(("Mona", "Hassan", "Mona Hassan"));
    }

    [Fact]
    public void SeedName_ProfileAlreadyNamed_ChangesNothing()
    {
        var account = UserAccount.Create("EG", "en");
        account.UpdateProfile(firstName: "Jane");

        account.SeedName("Mona", "Hassan");

        (account.FirstName, account.LastName).Should().Be(("Jane", (string?)null));
    }

    [Fact]
    public void SeedName_OnlyADisplayName_ChangesNothing()
    {
        var account = UserAccount.Create("EG", "en");
        _accountDb.UserAccounts.Add(account);
        _accountDb.Entry(account).Property(a => a.DisplayName).CurrentValue = "Jane Doe";

        account.SeedName("Mona", "Hassan");

        account.FirstName.Should().BeNull();
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(" ", "")]
    public void SeedName_Blank_ChangesNothing(string? first, string? last)
    {
        var account = UserAccount.Create("EG", "en");

        account.SeedName(first, last);

        (account.FirstName, account.LastName, account.DisplayName).Should().Be(((string?)null, (string?)null, (string?)null));
    }

    [Fact]
    public void SeedName_LongerThanTheColumn_IsCut()
    {
        var account = UserAccount.Create("EG", "en");

        account.SeedName(new string('a', 100), null);

        account.FirstName.Should().HaveLength(UserAccount.NameMaxLength);
    }

    // ── Apple ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Apple_NewAccountWithName_SavesItToTheProfile()
    {
        var result = await Separate(AppleHandler(ApplePayload("a-1"))
            .Handle(AppleCommand(given: "Mona", family: "Hassan"), CancellationToken.None));

        result.IsNewUser.Should().BeTrue();
        (await NameAsync(result.UserId)).Should().Be(("Mona", "Hassan"));
    }

    [Fact]
    public async Task Apple_ReturningUserWithName_LeavesTheProfileAlone()
    {
        var first = await Separate(AppleHandler(ApplePayload("a-1")).Handle(AppleCommand(), CancellationToken.None));

        await Separate(AppleHandler(ApplePayload("a-1"))
            .Handle(AppleCommand(given: "Mona", family: "Hassan"), CancellationToken.None));

        (await NameAsync(first.UserId)).Should().Be(((string?)null, (string?)null));
    }

    // ── Google ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Google_NewAccount_SavesTheIdTokenName()
    {
        var result = await GoogleHandler(new GoogleTokenPayload("g-1", null, false, "Mona", "Hassan"))
            .Handle(GoogleCommand(), CancellationToken.None);

        (await NameAsync(result.UserId)).Should().Be(("Mona", "Hassan"));
    }

    [Fact]
    public async Task Google_ReturningUser_DoesNotReplaceTheNameTheyChose()
    {
        var first = await GoogleHandler(new GoogleTokenPayload("g-1", null, false, "Mona", "Hassan"))
            .Handle(GoogleCommand(), CancellationToken.None);
        var account = await _accountDb.UserAccounts.SingleAsync(a => a.Id == first.UserId);
        account.UpdateProfile(firstName: "Mo");
        await _accountDb.SaveChangesAsync();

        await GoogleHandler(new GoogleTokenPayload("g-1", null, false, "Other", "Name"))
            .Handle(GoogleCommand(), CancellationToken.None);

        (await NameAsync(first.UserId)).Should().Be(("Mo", "Hassan"));
    }

    // ── Provisioner ───────────────────────────────────────────────────────

    [Fact]
    public async Task Provisioner_SeedName_UnknownAccount_DoesNothing()
    {
        var act = () => new UserAccountProvisioner(_accountDb).SeedNameAsync(Guid.NewGuid(), "Mona", "Hassan");

        await act.Should().NotThrowAsync();
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private async Task<(string? First, string? Last)> NameAsync(Guid userId)
    {
        _accountDb.ChangeTracker.Clear();
        var account = await _accountDb.UserAccounts.AsNoTracking().SingleAsync(a => a.Id == userId);
        return (account.FirstName, account.LastName);
    }

    private static AppleTokenPayload ApplePayload(string sub) =>
        new(sub, null, false, false,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(RawNonce))).ToLowerInvariant());

    private static ExchangeAppleTokenCommand AppleCommand(string? given = null, string? family = null) =>
        new("id-token", TestDeviceId, "test", "EG", null, RawNonce, GivenName: given, FamilyName: family);

    private static ExchangeGoogleTokenCommand GoogleCommand() => new("id-token", TestDeviceId, "test", "EG");

    private Task<AuthTokenResult> Separate(Task<AuthTokenResult> signIn) =>
        SocialLinkTestSupport.OrSeparateAsync(signIn, _db, new UserAccountProvisioner(_accountDb), _config);

    private ExchangeAppleTokenHandler AppleHandler(
        AppleTokenPayload payload, CapturingLinkMailer? mailer = null, RecordingAuditLogWriter? audit = null) => new(
        _db, new UserAccountProvisioner(_accountDb), new FakeAppleValidator(_config, payload),
        new UnconfiguredAppleTokenClient(), new AppleRefreshTokenCipher(_config),
        new AllowAllGeofence(), new JwtService(_config), new OtpService(_config, NullLogger<OtpService>.Instance),
        mailer ?? new CapturingLinkMailer(), audit ?? new RecordingAuditLogWriter(), NullLogger<ExchangeAppleTokenHandler>.Instance);

    private ExchangeGoogleTokenHandler GoogleHandler(GoogleTokenPayload payload) => new(
        _db, new UserAccountProvisioner(_accountDb), new FakeGoogleValidator(_config, payload),
        new AllowAllGeofence(), new JwtService(_config), new OtpService(_config, NullLogger<OtpService>.Instance),
        new CapturingLinkMailer(), new RecordingAuditLogWriter(), NullLogger<ExchangeGoogleTokenHandler>.Instance);

    private sealed class NullDispatcher : Balsm.SharedKernel.Events.IDomainEventDispatcher
    {
        public Task DispatchEventsAsync(
            IEnumerable<Balsm.SharedKernel.Events.IDomainEvent> events, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class AllowAllGeofence : IGeofenceService
    {
        public Task<bool> IsDeniedAsync(string countryCode, CancellationToken ct = default) => Task.FromResult(false);
    }

    private sealed class FakeGoogleValidator(IConfiguration config, GoogleTokenPayload payload)
        : GoogleOidcValidator(config, NullLogger<GoogleOidcValidator>.Instance)
    {
        public override Task<GoogleTokenPayload?> ValidateAsync(string idToken, CancellationToken ct) =>
            Task.FromResult<GoogleTokenPayload?>(payload);
    }

    private sealed class UnconfiguredAppleTokenClient()
        : AppleTokenClient(null!, new ConfigurationBuilder().Build(), NullLogger<AppleTokenClient>.Instance);

    private sealed class FakeAppleValidator(IConfiguration config, AppleTokenPayload payload)
        : AppleOidcValidator(config, null!, null!, NullLogger<AppleOidcValidator>.Instance)
    {
        public override Task<AppleTokenPayload?> ValidateAsync(string idToken, CancellationToken ct) =>
            Task.FromResult<AppleTokenPayload?>(payload);
    }
}
