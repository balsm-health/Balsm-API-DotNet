using Balsm.Account.Domain.Entities;
using Balsm.Account.Infrastructure.Data;
using Balsm.Auth.Application.Commands;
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
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Balsm.Auth.Tests;

/// <summary>
/// One entry for everyone: email + password, falling back to an emailed code.
///
/// The client cannot be told whether an account exists — it is what the flow
/// hides — so neither endpoint may answer that question, and verify has to
/// sign an existing user in rather than refuse them.
/// </summary>
public sealed class MergedAuthFlowTests : IDisposable
{
    private readonly AuthDbContext _db;
    private readonly AccountDbContext _accountDb;
    private readonly SqliteConnection _connection;
    private readonly SqliteConnection _accountConnection;
    private readonly InMemoryRateLimitStore _store;
    private readonly OtpRateLimitPolicies _rateLimits;
    private readonly IConfiguration _config;

    public MergedAuthFlowTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _accountConnection = new SqliteConnection("Data Source=:memory:");
        _accountConnection.Open();

        var services = new ServiceCollection();
        services.AddSingleton<Balsm.SharedKernel.Events.IDomainEventDispatcher, NullDispatcher>();
        services.AddDbContext<AuthDbContext>(o => o.UseSqlite(_connection));
        services.AddDbContext<AccountDbContext>(o => o.UseSqlite(_accountConnection));
        services.AddMemoryCache();

        var sp = services.BuildServiceProvider();
        _db = sp.GetRequiredService<AuthDbContext>();
        _db.Database.EnsureCreated();
        _accountDb = sp.GetRequiredService<AccountDbContext>();
        _accountDb.Database.EnsureCreated();

        _store = new InMemoryRateLimitStore(sp.GetRequiredService<IMemoryCache>());
        _rateLimits = new OtpRateLimitPolicies(_store, NullLogger<OtpRateLimitPolicies>.Instance);

        _config = Config();
    }

    private static IConfiguration Config(
        string? devCode = null, string? devEmails = "@test.com", string? revealExisting = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Otp:HmacSecret"] = "test-otp-hmac-secret",
            ["Jwt:Secret"] = "test-secret-at-least-32-bytes-long!!",
            ["Otp:LinkBaseUrl"] = "http://localhost:5000",
            ["Otp:DevCode"] = devCode,
            ["Otp:DevCodeEmails"] = devEmails,
            ["Auth:SignUp:RevealExisting"] = revealExisting,
        }).Build();

    private static readonly Guid TestDeviceId = Guid.Parse("00000000-0000-0000-0000-000000000010");

    private RequestOtpHandler RequestHandler(IConfiguration? config = null)
    {
        config ??= _config;
        return new(
            _db, new OtpService(config, NullLogger<OtpService>.Instance), _rateLimits, Guard(config), config,
            NullLogger<RequestOtpHandler>.Instance);
    }

    private SignUpGuard Guard(IConfiguration config) => new(_store, config, NullLogger<SignUpGuard>.Instance);

    private VerifyOtpHandler VerifyHandler(IConfiguration? config = null, string environment = "Development") => new(
        _db, new AccountProvisioner(_accountDb), new JwtService(config ?? _config),
        new OtpService(config ?? _config, NullLogger<OtpService>.Instance),
        new DevOtpCodePolicy(config ?? _config, new FakeEnvironment(environment),
            NullLogger<DevOtpCodePolicy>.Instance),
        _deletedAccounts);

    private readonly FakeDeletedAccountRegistry _deletedAccounts = new();

    private ResetPasswordHandler ResetHandler(IConfiguration? config = null, string environment = "Development") =>
        new(_db, new PasswordHasher(), new OtpService(config ?? _config, NullLogger<OtpService>.Instance),
            new DevOtpCodePolicy(config ?? _config, new FakeEnvironment(environment),
                NullLogger<DevOtpCodePolicy>.Instance));

    private async Task<Guid> SeedIdentityAsync(string email, string? password = null)
    {
        var account = UserAccount.Create(countryCode: "EG", preferredLanguage: "ar-EG");
        _accountDb.UserAccounts.Add(account);
        await _accountDb.SaveChangesAsync();

        var identity = UserIdentity.Create(account.Id, "email", email, email);
        identity.ConfirmEmail(DateTime.UtcNow);
        if (password is not null) identity.SetPasswordHash(new PasswordHasher().Hash(password));
        _db.UserIdentities.Add(identity);
        await _db.SaveChangesAsync();
        return account.Id;
    }

    private async Task<string> SeedChallengeAsync(string email)
    {
        var otp = new OtpService(_config, NullLogger<OtpService>.Instance);
        var (code, hash, _, linkHash, expiresAt) = otp.Generate();
        _db.OtpChallenges.Add(OtpChallenge.Create(email, hash, expiresAt, linkHash));
        await _db.SaveChangesAsync();
        return code;
    }

    private async Task<UserRefreshToken> SeedRefreshTokenAsync(Guid userId)
    {
        var token = UserRefreshToken.Create(userId, "hash-of-an-older-session", TestDeviceId, DateTime.UtcNow.AddDays(30));
        _db.UserRefreshTokens.Add(token);
        await _db.SaveChangesAsync();
        return token;
    }

    // ── The code request answers the same way either way ──────────────────

    [Fact]
    public async Task RequestOtp_Continue_IssuesAChallenge_ForAnUnknownEmail()
    {
        await RequestHandler().Handle(
            new RequestOtpCommand("stranger@test.com", "EG", null, OtpPurpose.Continue, "1.1.1.1"),
            CancellationToken.None);

        (await _db.OtpChallenges.CountAsync(c => c.EmailNormalized == "stranger@test.com"))
            .Should().Be(1);
    }

    [Fact]
    public async Task RequestOtp_Continue_IssuesAChallenge_ForAKnownEmail()
    {
        // The old Register purpose threw EmailAlreadyRegistered here, which told
        // any anonymous caller that this address has a Balsm account.
        await SeedIdentityAsync("known@test.com");

        await RequestHandler().Handle(
            new RequestOtpCommand("known@test.com", "EG", null, OtpPurpose.Continue, "1.1.1.1"),
            CancellationToken.None);

        (await _db.OtpChallenges.CountAsync(c => c.EmailNormalized == "known@test.com"))
            .Should().Be(1);
    }

    // ── Sign-up names a known address only while strict ───────────────────

    [Fact]
    public async Task RequestOtp_SignUp_IssuesAChallenge_ForAKnownEmail_WhenNotStrict()
    {
        await SeedIdentityAsync("known@test.com");

        await RequestHandler().Handle(
            new RequestOtpCommand("known@test.com", "EG", null, OtpPurpose.SignUp, "1.1.1.1"),
            CancellationToken.None);

        (await _db.OtpChallenges.CountAsync(c => c.EmailNormalized == "known@test.com")).Should().Be(1);
    }

    [Fact]
    public async Task RequestOtp_SignUp_RefusesAKnownEmail_WhenStrict()
    {
        await SeedIdentityAsync("known@test.com");

        var request = () => RequestHandler(Config(revealExisting: "on")).Handle(
            new RequestOtpCommand("known@test.com", "EG", null, OtpPurpose.SignUp, "1.1.1.1"),
            CancellationToken.None);

        await request.Should().ThrowAsync<EmailRegisteredException>();
        (await _db.OtpChallenges.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task RequestOtp_SignUp_RefusesAKnownEmail_AfterTheGuardTrips()
    {
        await SeedIdentityAsync("known@test.com");
        await Guard(_config).TripAsync("test");

        var request = () => RequestHandler().Handle(
            new RequestOtpCommand("known@test.com", "EG", null, OtpPurpose.SignUp, "1.1.1.1"),
            CancellationToken.None);

        await request.Should().ThrowAsync<EmailRegisteredException>();
    }

    [Fact]
    public async Task RequestOtp_SignUp_IssuesAChallenge_ForAnUnknownEmail_WhenStrict()
    {
        await RequestHandler(Config(revealExisting: "on")).Handle(
            new RequestOtpCommand("stranger@test.com", "EG", null, OtpPurpose.SignUp, "1.1.1.1"),
            CancellationToken.None);

        (await _db.OtpChallenges.CountAsync(c => c.EmailNormalized == "stranger@test.com")).Should().Be(1);
    }

    [Fact]
    public async Task RequestOtp_Continue_IssuesAChallenge_ForAKnownEmail_WhenStrict()
    {
        await SeedIdentityAsync("known@test.com");

        await RequestHandler(Config(revealExisting: "on")).Handle(
            new RequestOtpCommand("known@test.com", "EG", null, OtpPurpose.Continue, "1.1.1.1"),
            CancellationToken.None);

        (await _db.OtpChallenges.CountAsync(c => c.EmailNormalized == "known@test.com")).Should().Be(1);
    }

    // ── Verify signs in or creates, and says which ────────────────────────

    [Fact]
    public async Task VerifyOtp_ExistingIdentity_SignsThemIn()
    {
        var userId = await SeedIdentityAsync("returning@test.com", password: "correct-horse");
        var code = await SeedChallengeAsync("returning@test.com");

        var result = await VerifyHandler().Handle(
            new VerifyOtpCommand("returning@test.com", code, TestDeviceId, "iPhone"),
            CancellationToken.None);

        result.IsNewUser.Should().BeFalse();
        result.UserId.Should().Be(userId, "the existing account is signed in, not duplicated");
        (await _db.UserIdentities.CountAsync(i => i.EmailNormalized == "returning@test.com")).Should().Be(1);
    }

    [Fact]
    public async Task VerifyOtp_ExistingIdentity_LeavesThePasswordAlone()
    {
        // Verifying a code proves the mailbox, not an intent to change
        // credentials. A typo at the password field must not cost someone the
        // password they actually have.
        await SeedIdentityAsync("returning@test.com", password: "correct-horse");
        var before = (await _db.UserIdentities.SingleAsync()).PasswordHash;
        var code = await SeedChallengeAsync("returning@test.com");

        await VerifyHandler().Handle(
            new VerifyOtpCommand("returning@test.com", code, TestDeviceId, "iPhone"),
            CancellationToken.None);

        (await _db.UserIdentities.SingleAsync()).PasswordHash.Should().Be(before);
    }

    [Fact]
    public async Task VerifyOtp_UnknownEmail_CreatesTheAccount()
    {
        var code = await SeedChallengeAsync("newcomer@test.com");

        var result = await VerifyHandler().Handle(
            new VerifyOtpCommand("newcomer@test.com", code, TestDeviceId, "iPhone"),
            CancellationToken.None);

        result.IsNewUser.Should().BeTrue();
        (await _db.UserIdentities.CountAsync(i => i.EmailNormalized == "newcomer@test.com")).Should().Be(1);
    }

    // ── Offline accounts: the client may propose its own id ───────────────

    private static readonly Guid OfflineId = Guid.CreateVersion7();

    [Fact]
    public async Task VerifyOtp_NewEmail_AdoptsAFreeClientId()
    {
        var code = await SeedChallengeAsync("offline@test.com");

        var result = await VerifyHandler().Handle(
            new VerifyOtpCommand("offline@test.com", code, TestDeviceId, "iPhone", OfflineId),
            CancellationToken.None);

        result.IsNewUser.Should().BeTrue();
        result.AdoptedClientId.Should().BeTrue();
        result.UserId.Should().Be(OfflineId);
        (await _accountDb.UserAccounts.AnyAsync(a => a.Id == OfflineId)).Should().BeTrue();
    }

    [Fact]
    public async Task VerifyOtp_NewEmail_TakenClientId_GetsAFreshIdNotTheOwners()
    {
        var ownerId = await SeedIdentityAsync("owner@test.com");
        var code = await SeedChallengeAsync("attacker@test.com");

        var result = await VerifyHandler().Handle(
            new VerifyOtpCommand("attacker@test.com", code, TestDeviceId, "iPhone", ownerId),
            CancellationToken.None);

        result.IsNewUser.Should().BeTrue();
        result.AdoptedClientId.Should().BeFalse();
        result.UserId.Should().NotBe(ownerId, "a known id must never attach to someone else's account");
    }

    [Fact]
    public async Task VerifyOtp_NewEmail_PurgedUsersClientId_GetsAFreshId()
    {
        // A UUIDv7 id (the only kind the provisioner would adopt) whose
        // account row deletion has purged, leaving the identity behind.
        var purgedId = Guid.CreateVersion7();
        var identity = UserIdentity.Create(purgedId, "email", "purged@test.com", "purged@test.com");
        identity.ConfirmEmail(DateTime.UtcNow);
        _db.UserIdentities.Add(identity);
        await _db.SaveChangesAsync();
        var code = await SeedChallengeAsync("newcomer@test.com");

        var result = await VerifyHandler().Handle(
            new VerifyOtpCommand("newcomer@test.com", code, TestDeviceId, "iPhone", purgedId),
            CancellationToken.None);

        result.IsNewUser.Should().BeTrue();
        result.AdoptedClientId.Should().BeFalse();
        result.UserId.Should().NotBe(purgedId, "a purged user's id still has identities pointing at it");
        (await _accountDb.UserAccounts.AnyAsync(a => a.Id == purgedId)).Should().BeFalse();
    }

    [Fact]
    public async Task VerifyOtp_NewEmail_ErasedUsersClientId_GetsAFreshId()
    {
        // The purge erases the account row and the identities, so nothing in
        // Auth or Account remembers the id; the deletion log still does.
        var erasedId = Guid.CreateVersion7();
        _deletedAccounts.Deleted.Add(erasedId);
        var code = await SeedChallengeAsync("reuser@test.com");

        var result = await VerifyHandler().Handle(
            new VerifyOtpCommand("reuser@test.com", code, TestDeviceId, "iPhone", erasedId),
            CancellationToken.None);

        result.IsNewUser.Should().BeTrue();
        result.AdoptedClientId.Should().BeFalse();
        result.UserId.Should().NotBe(erasedId, "a deleted account's id must not be handed out again");
    }

    [Fact]
    public async Task VerifyOtp_NewEmail_NonV7ClientId_GetsAFreshId()
    {
        var code = await SeedChallengeAsync("v4@test.com");
        var v4 = Guid.NewGuid();

        var result = await VerifyHandler().Handle(
            new VerifyOtpCommand("v4@test.com", code, TestDeviceId, "iPhone", v4),
            CancellationToken.None);

        result.AdoptedClientId.Should().BeFalse();
        result.UserId.Should().NotBe(v4);
    }

    [Fact]
    public async Task VerifyOtp_ExistingEmail_IgnoresClientId()
    {
        var userId = await SeedIdentityAsync("returning2@test.com");
        var code = await SeedChallengeAsync("returning2@test.com");

        var result = await VerifyHandler().Handle(
            new VerifyOtpCommand("returning2@test.com", code, TestDeviceId, "iPhone", OfflineId),
            CancellationToken.None);

        result.IsNewUser.Should().BeFalse();
        result.AdoptedClientId.Should().BeFalse();
        result.UserId.Should().Be(userId);
        (await _accountDb.UserAccounts.AnyAsync(a => a.Id == OfflineId)).Should().BeFalse();
    }

    [Fact]
    public async Task VerifyOtp_NoClientId_BehavesAsBefore()
    {
        var code = await SeedChallengeAsync("plain@test.com");

        var result = await VerifyHandler().Handle(
            new VerifyOtpCommand("plain@test.com", code, TestDeviceId, "iPhone"),
            CancellationToken.None);

        result.IsNewUser.Should().BeTrue();
        result.AdoptedClientId.Should().BeFalse();
    }

    // ── The dev bypass is a development bypass ────────────────────────────

    [Fact]
    public async Task VerifyOtp_DevCode_IsRefusedInProduction()
    {
        // A fixed always-valid code creates accounts and issues tokens for any
        // address. Configuration discipline is not a control; refuse it here.
        var config = Config(devCode: "000000");
        await SeedChallengeAsync("victim@test.com");

        var verify = () => VerifyHandler(config, environment: "Production").Handle(
            new VerifyOtpCommand("victim@test.com", "000000", TestDeviceId, "iPhone"),
            CancellationToken.None);

        await verify.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task VerifyOtp_DevCode_WorksInStagingForAnAllowlistedAddressThatAskedForACode()
    {
        var config = Config(devCode: "000000");
        await SeedChallengeAsync("tester@test.com");

        var result = await VerifyHandler(config, environment: "Staging").Handle(
            new VerifyOtpCommand("tester@test.com", "000000", TestDeviceId, "iPhone"),
            CancellationToken.None);

        result.IsNewUser.Should().BeTrue();
    }

    [Fact]
    public async Task VerifyOtp_DevCode_IsRefusedWithoutARequestedCode()
    {
        // It short-circuits delivery, not the flow. Without this, the fixed
        // code alone mints an account for any allowlisted address.
        var config = Config(devCode: "000000");

        var verify = () => VerifyHandler(config, environment: "Staging").Handle(
            new VerifyOtpCommand("tester@test.com", "000000", TestDeviceId, "iPhone"),
            CancellationToken.None);

        await verify.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task VerifyOtp_DevCode_IsRefusedForAnAddressOutsideTheAllowlist()
    {
        var config = Config(devCode: "000000", devEmails: "@balsm.test");
        await SeedChallengeAsync("someone@gmail.com");

        var verify = () => VerifyHandler(config, environment: "Staging").Handle(
            new VerifyOtpCommand("someone@gmail.com", "000000", TestDeviceId, "iPhone"),
            CancellationToken.None);

        await verify.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task ResetPassword_DevCode_IsRefusedInProduction()
    {
        // This path had no environment check at all: a DevCode in production
        // config reset any account's password given only its address.
        var config = Config(devCode: "000000");
        await SeedIdentityAsync("owner@test.com", password: "old-password");

        var reset = () => ResetHandler(config, environment: "Production").Handle(
            new ResetPasswordCommand("owner@test.com", "000000", "a-new-password"), CancellationToken.None);

        await reset.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task ResetPassword_DevCode_IsRefusedForAnAddressOutsideTheAllowlist()
    {
        var config = Config(devCode: "000000", devEmails: "@balsm.test");
        await SeedIdentityAsync("someone@gmail.com", password: "old-password");

        var reset = () => ResetHandler(config, environment: "Staging").Handle(
            new ResetPasswordCommand("someone@gmail.com", "000000", "a-new-password"), CancellationToken.None);

        await reset.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    // ── A new password ends every other session ───────────────────────────

    [Fact]
    public async Task SetPassword_RevokesRefreshTokensFromOtherSessions()
    {
        // Someone changes their password because they think a session is not
        // theirs. A refresh token that outlives the change keeps the intruder in
        // for up to 30 days.
        var userId = await SeedIdentityAsync("owner@test.com", password: "old-password");
        var stolen = await SeedRefreshTokenAsync(userId);

        await new SetPasswordHandler(_db, new PasswordHasher()).Handle(
            new SetPasswordCommand(userId, "a-new-password", "old-password"), CancellationToken.None);

        (await _db.UserRefreshTokens.SingleAsync(t => t.Id == stolen.Id)).IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task ResetPassword_RevokesRefreshTokensFromOtherSessions()
    {
        var userId = await SeedIdentityAsync("forgetful@test.com", password: "old-password");
        var stolen = await SeedRefreshTokenAsync(userId);
        var code = await SeedChallengeAsync("forgetful@test.com");

        await ResetHandler().Handle(
            new ResetPasswordCommand("forgetful@test.com", code, "a-new-password"), CancellationToken.None);

        (await _db.UserRefreshTokens.SingleAsync(t => t.Id == stolen.Id)).IsActive.Should().BeFalse();
    }

    // ── Guessing is capped ────────────────────────────────────────────────
    //
    // A code is six digits and lives ten minutes. Without a cap on tries, it
    // can be guessed. Each code allows OtpChallenge.MaxAttempts tries, and five
    // failures for one address in ten minutes lock it for fifteen, whether the
    // failures were codes or passwords.

    private PasswordSignInHandler PasswordHandler() =>
        new(_db, new PasswordHasher(), new JwtService(_config));

    private static string WrongCodeFor(string code) => code == "000000" ? "111111" : "000000";

    [Fact]
    public async Task VerifyOtp_StillAcceptsTheRightCode_AfterAFewWrongOnes()
    {
        var code = await SeedChallengeAsync("typo@test.com");
        for (var i = 0; i < OtpChallenge.MaxAttempts - 1; i++)
        {
            var wrong = () => VerifyHandler().Handle(
                new VerifyOtpCommand("typo@test.com", WrongCodeFor(code), TestDeviceId, "iPhone"),
                CancellationToken.None);
            await wrong.Should().ThrowAsync<UnauthorizedAccessException>();
        }

        var result = await VerifyHandler().Handle(
            new VerifyOtpCommand("typo@test.com", code, TestDeviceId, "iPhone"), CancellationToken.None);

        result.AccessToken.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task VerifyOtp_RefusesTheRightCode_OnceItsTriesAreUsedUp()
    {
        var code = await SeedChallengeAsync("guessed@test.com");
        for (var i = 0; i < OtpChallenge.MaxAttempts; i++)
        {
            var wrong = () => VerifyHandler().Handle(
                new VerifyOtpCommand("guessed@test.com", WrongCodeFor(code), TestDeviceId, "iPhone"),
                CancellationToken.None);
            await wrong.Should().ThrowAsync<Exception>();
        }

        var right = () => VerifyHandler().Handle(
            new VerifyOtpCommand("guessed@test.com", code, TestDeviceId, "iPhone"), CancellationToken.None);

        await right.Should().ThrowAsync<Exception>("a code that has been guessed at five times is spent");
        (await _db.UserIdentities.AnyAsync(i => i.EmailNormalized == "guessed@test.com")).Should().BeFalse();
    }

    [Fact]
    public async Task VerifyOtp_FiveWrongCodes_LockTheAddress_EvenForANewCode()
    {
        var first = await SeedChallengeAsync("locked@test.com");
        for (var i = 0; i < 5; i++)
        {
            var wrong = () => VerifyHandler().Handle(
                new VerifyOtpCommand("locked@test.com", WrongCodeFor(first), TestDeviceId, "iPhone"),
                CancellationToken.None);
            await wrong.Should().ThrowAsync<Exception>();
        }
        var fresh = await SeedChallengeAsync("locked@test.com");

        var right = () => VerifyHandler().Handle(
            new VerifyOtpCommand("locked@test.com", fresh, TestDeviceId, "iPhone"), CancellationToken.None);

        await right.Should().ThrowAsync<AccountLockedException>();
    }

    [Fact]
    public async Task RequestOtp_IsRefused_WhileTheAddressIsLocked()
    {
        var code = await SeedChallengeAsync("locked@test.com");
        for (var i = 0; i < 5; i++)
        {
            var wrong = () => VerifyHandler().Handle(
                new VerifyOtpCommand("locked@test.com", WrongCodeFor(code), TestDeviceId, "iPhone"),
                CancellationToken.None);
            await wrong.Should().ThrowAsync<Exception>();
        }

        var request = () => RequestHandler().Handle(
            new RequestOtpCommand("locked@test.com", "EG", null, OtpPurpose.Continue, "1.1.1.1"),
            CancellationToken.None);

        await request.Should().ThrowAsync<AccountLockedException>();
    }

    [Fact]
    public async Task ResetPassword_WrongCodes_CountTowardsTheLock()
    {
        await SeedIdentityAsync("reset@test.com", password: "old-password");
        var code = await SeedChallengeAsync("reset@test.com");
        for (var i = 0; i < 5; i++)
        {
            var wrong = () => ResetHandler().Handle(
                new ResetPasswordCommand("reset@test.com", WrongCodeFor(code), "a-new-password"),
                CancellationToken.None);
            await wrong.Should().ThrowAsync<Exception>();
        }
        var fresh = await SeedChallengeAsync("reset@test.com");

        var right = () => ResetHandler().Handle(
            new ResetPasswordCommand("reset@test.com", fresh, "a-new-password"), CancellationToken.None);

        await right.Should().ThrowAsync<AccountLockedException>();
    }

    [Fact]
    public async Task PasswordSignIn_FiveWrongPasswords_LockTheAddress()
    {
        await SeedIdentityAsync("pw@test.com", password: "correct-horse");
        for (var i = 0; i < 5; i++)
        {
            var wrong = await PasswordHandler().Handle(
                new PasswordSignInCommand("pw@test.com", "wrong-guess", TestDeviceId, "iPhone"),
                CancellationToken.None);
            wrong.Error.Should().Be(Balsm.Auth.Domain.AuthErrors.InvalidCredentials);
        }

        var right = () => PasswordHandler().Handle(
            new PasswordSignInCommand("pw@test.com", "correct-horse", TestDeviceId, "iPhone"),
            CancellationToken.None);

        (await right.Should().ThrowAsync<AccountLockedException>())
            .Which.LockedUntil.Should().BeAfter(DateTime.UtcNow.AddMinutes(14), "the wait the apps count down from");
    }

    [Fact]
    public async Task PasswordSignIn_AnUnknownAddress_LocksTheSameWay()
    {
        // Locking only real accounts would tell a caller which addresses exist.
        for (var i = 0; i < 5; i++)
        {
            await PasswordHandler().Handle(
                new PasswordSignInCommand("nobody@test.com", "wrong-guess", TestDeviceId, "iPhone"),
                CancellationToken.None);
        }

        var next = () => PasswordHandler().Handle(
            new PasswordSignInCommand("nobody@test.com", "wrong-guess", TestDeviceId, "iPhone"),
            CancellationToken.None);

        await next.Should().ThrowAsync<AccountLockedException>();
    }

    [Fact]
    public async Task PasswordSignIn_ASuccess_ClearsThePastFailures()
    {
        await SeedIdentityAsync("pw@test.com", password: "correct-horse");
        async Task WrongTimes(int n)
        {
            for (var i = 0; i < n; i++)
                await PasswordHandler().Handle(
                    new PasswordSignInCommand("pw@test.com", "wrong-guess", TestDeviceId, "iPhone"),
                    CancellationToken.None);
        }

        await WrongTimes(4);
        (await PasswordHandler().Handle(
            new PasswordSignInCommand("pw@test.com", "correct-horse", TestDeviceId, "iPhone"),
            CancellationToken.None)).IsSuccess.Should().BeTrue();
        await WrongTimes(4);

        var right = await PasswordHandler().Handle(
            new PasswordSignInCommand("pw@test.com", "correct-horse", TestDeviceId, "iPhone"),
            CancellationToken.None);

        right.IsSuccess.Should().BeTrue("four failures after a success are not five in a row");
    }

    public void Dispose()
    {
        _db.Dispose();
        _accountDb.Dispose();
        _connection.Dispose();
        _accountConnection.Dispose();
    }

    private sealed class NullDispatcher : Balsm.SharedKernel.Events.IDomainEventDispatcher
    {
        public Task DispatchEventsAsync(
            IEnumerable<Balsm.SharedKernel.Events.IDomainEvent> events, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Balsm.Tests";
        public string ContentRootPath { get; set; } = string.Empty;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}

file sealed class AccountProvisioner(AccountDbContext db) : Balsm.SharedKernel.Contracts.IUserAccountProvisioner
{
    public async Task<Guid> ProvisionAsync(string countryCode, string preferredLanguage, CancellationToken ct = default)
    {
        var account = UserAccount.Create(countryCode: countryCode, preferredLanguage: preferredLanguage);
        db.UserAccounts.Add(account);
        await db.SaveChangesAsync(ct);
        return account.Id;
    }

    public Task<Guid> ProvisionWithPreferredIdAsync(
        string countryCode, string preferredLanguage, Guid preferredId, CancellationToken ct = default) =>
        new Balsm.Account.Infrastructure.Services.UserAccountProvisioner(db)
            .ProvisionWithPreferredIdAsync(countryCode, preferredLanguage, preferredId, ct);

    public Task SeedNameAsync(Guid accountId, string? firstName, string? lastName, CancellationToken ct = default) =>
        new Balsm.Account.Infrastructure.Services.UserAccountProvisioner(db).SeedNameAsync(accountId, firstName, lastName, ct);
}
