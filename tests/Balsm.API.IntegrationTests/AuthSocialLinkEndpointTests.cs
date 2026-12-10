using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Balsm.Account.Domain.Entities;
using Balsm.Account.Infrastructure.Data;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Auth.Infrastructure.Services;
using Balsm.Infrastructure.Audit;
using Balsm.Infrastructure.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Balsm.API.IntegrationTests;

/// <summary>
/// A first Apple/Google sign-in whose email already has an account (or whose
/// address Apple hid) is held back with 409 <c>AccountLinkRequired</c>; the
/// person links it to the existing account after an emailed code
/// (<c>/auth/social/link/code</c> + <c>/verify</c>) or creates a separate
/// account (<c>/auth/social/link/separate</c>). Each test builds its own host
/// (fresh rate-limit counters). The fake validators read the ID token as
/// <c>sub|email</c> (Google, verified) or <c>sub|email|private</c> (Apple).
/// </summary>
public sealed partial class AuthSocialLinkEndpointTests(LiteWebAppFactory factory)
    : IClassFixture<LiteWebAppFactory>
{
    private const string RawNonce = "link-nonce";

    private WebApplicationFactory<Program> Host(
        CapturingLinkMailer mailer, bool enabled = true, RecordingAuditLogWriter? audit = null, bool? autoLink = null,
        bool? legacyAutoLink = null) =>
        factory.WithWebHostBuilder(b =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["SocialSignIn:Enabled"] = enabled ? "true" : "false",
                ["Google:ClientId"] = "test.apps.googleusercontent.com",
                ["Apple:ClientId"] = "app.balsm.test",
            };
            if (autoLink is { } on) settings["SocialSignIn:AutoLinkVerifiedConsumerEmail"] = on ? "true" : "false";
            if (legacyAutoLink is { } legacy) settings["SocialSignIn:AutoLinkGoogleManaged"] = legacy ? "true" : "false";
            foreach (var (key, value) in settings) b.UseSetting(key, value);
            b.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<GoogleOidcValidator>();
                services.AddScoped<GoogleOidcValidator, PipeGoogleValidator>();
                services.RemoveAll<AppleOidcValidator>();
                services.AddScoped<AppleOidcValidator, PipeAppleValidator>();
                services.RemoveAll<ISocialLinkMailer>();
                services.AddSingleton<ISocialLinkMailer>(mailer);
                if (audit is not null)
                {
                    services.RemoveAll<IAuditLogWriter>();
                    services.AddSingleton<IAuditLogWriter>(audit);
                }
            });
        });

    private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    private static async Task<Guid> SeedAccountAsync(
        WebApplicationFactory<Program> host, string email, params UserIdentity[] more)
    {
        using var scope = host.Services.CreateScope();
        var accountDb = scope.ServiceProvider.GetRequiredService<AccountDbContext>();
        var account = UserAccount.Create(countryCode: "EG", preferredLanguage: "en");
        accountDb.UserAccounts.Add(account);
        await accountDb.SaveChangesAsync();
        var authDb = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
        var identity = UserIdentity.CreateEmail(account.Id, email);
        identity.ConfirmEmail(DateTime.UtcNow);
        authDb.UserIdentities.Add(identity);
        foreach (var other in more)
            authDb.UserIdentities.Add(UserIdentity.Create(account.Id, other.Provider, other.ProviderSubject, other.EmailNormalized));
        await authDb.SaveChangesAsync();
        return account.Id;
    }

    private static Task<HttpResponseMessage> GoogleAsync(WebApplicationFactory<Program> host, string sub, string? email) =>
        host.CreateClient().PostAsJsonAsync("/auth/google", new
        {
            id_token = $"{sub}|{email}",
            device_id = Guid.NewGuid(),
            device_label = "test",
            country_code = "EG",
        });

    private static Task<HttpResponseMessage> AppleAsync(
        WebApplicationFactory<Program> host, string sub, string? email, bool isPrivate = false) =>
        host.CreateClient().PostAsJsonAsync("/auth/apple", new
        {
            id_token = $"{sub}|{email}|{(isPrivate ? "private" : "")}",
            device_id = Guid.NewGuid(),
            device_label = "test",
            country_code = "EG",
            nonce = RawNonce,
        });

    private static async Task<JsonElement> LinkOfferAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("AccountLinkRequired");
        return json.RootElement.GetProperty("error").GetProperty("link").Clone();
    }

    private static Task<HttpResponseMessage> CodeAsync(
        WebApplicationFactory<Program> host, string ticket, string? email = null) =>
        host.CreateClient().PostAsJsonAsync("/auth/social/link/code", new { ticket, email, language = "en" });

    private static Task<HttpResponseMessage> VerifyAsync(WebApplicationFactory<Program> host, string ticket, string code) =>
        host.CreateClient().PostAsJsonAsync("/auth/social/link/verify",
            new { ticket, code, device_id = Guid.NewGuid(), device_label = "test" });

    private static Task<HttpResponseMessage> SeparateAsync(WebApplicationFactory<Program> host, string ticket) =>
        host.CreateClient().PostAsJsonAsync("/auth/social/link/separate",
            new { ticket, device_id = Guid.NewGuid(), device_label = "test" });

    private static async Task<JsonElement> DataAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("data").Clone();
    }

    private static async Task<List<UserIdentity>> IdentitiesAsync(WebApplicationFactory<Program> host)
    {
        using var scope = host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AuthDbContext>().UserIdentities.AsNoTracking().ToListAsync();
    }

    private static string WrongCode(string code) => code == "000000" ? "111111" : "000000";

    [Fact]
    public async Task PostGoogle_VerifiedEmailHasAccount_Returns409OfferAndCreatesNothing()
    {
        var mailer = new CapturingLinkMailer();
        using var host = Host(mailer);
        var email = $"{Unique("match")}@example.test";
        var userId = await SeedAccountAsync(host, email);
        var sub = Unique("g");

        var offer = await LinkOfferAsync(await GoogleAsync(host, sub, email.ToUpperInvariant()));

        offer.GetProperty("reason").GetString().Should().Be("email_match");
        offer.GetProperty("provider").GetString().Should().Be("google");
        offer.GetProperty("email").GetString().Should().Be(email);
        offer.GetProperty("account_since").GetString().Should().MatchRegex(@"^\d{4}-\d{2}$");
        offer.GetProperty("sign_in_methods").EnumerateArray().Select(e => e.GetString()).Should().Equal("email");
        offer.GetProperty("has_password").GetBoolean().Should().BeFalse();
        offer.GetProperty("provider_already_linked").GetBoolean().Should().BeFalse();
        offer.GetProperty("expires_in_seconds").GetInt32().Should().Be(600);
        offer.GetProperty("ticket").GetString().Should().NotBeNullOrWhiteSpace();
        (await IdentitiesAsync(host)).Should().NotContain(i => i.ProviderSubject == sub);
        mailer.Codes.Should().BeEmpty();
        _ = userId;
    }

    [Fact]
    public async Task PostGoogle_GmailHasAccount_LinksAndSignsInToIt()
    {
        var mailer = new CapturingLinkMailer();
        using var host = Host(mailer);
        var local = Unique("gm").Replace("-", "");
        var email = $"{local}@gmail.com";
        var userId = await SeedAccountAsync(host, email);
        var sub = Unique("g");

        var response = await GoogleAsync(host, sub, $"{local[..3]}.{local[3..]}@gmail.com");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var data = await DataAsync(response);
        data.GetProperty("user_id").GetGuid().Should().Be(userId);
        data.GetProperty("is_new_user").GetBoolean().Should().BeFalse();
        data.GetProperty("linked_existing").GetBoolean().Should().BeTrue();
        (await IdentitiesAsync(host)).Single(i => i.ProviderSubject == sub).UserId.Should().Be(userId);
        mailer.Notices.Should().ContainSingle().Which.Should().Be((email, "google"));
        mailer.Codes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, HttpStatusCode.OK)]
    [InlineData(false, HttpStatusCode.Conflict)]
    public async Task PostGoogle_GmailHasAccount_AutoLinkSwitchDecides(bool autoLink, HttpStatusCode expected)
    {
        var mailer = new CapturingLinkMailer();
        using var host = Host(mailer, autoLink: autoLink);
        var local = Unique("sw").Replace("-", "");
        var userId = await SeedAccountAsync(host, $"{local}@gmail.com");

        var response = await GoogleAsync(host, Unique("g"), $"{local}@gmail.com");

        response.StatusCode.Should().Be(expected);
        if (autoLink)
        {
            var data = await DataAsync(response);
            (data.GetProperty("user_id").GetGuid(), data.GetProperty("linked_existing").GetBoolean()).Should().Be((userId, true));
        }
        else
        {
            (await LinkOfferAsync(response)).GetProperty("reason").GetString().Should().Be("email_match");
            mailer.Notices.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task PostGoogle_LegacySwitchOffWithoutTheNewOne_StillHoldsBack()
    {
        var mailer = new CapturingLinkMailer();
        using var host = Host(mailer, legacyAutoLink: false);
        var local = Unique("lg").Replace("-", "");
        await SeedAccountAsync(host, $"{local}@gmail.com");

        var response = await GoogleAsync(host, Unique("g"), $"{local}@gmail.com");

        (await LinkOfferAsync(response)).GetProperty("reason").GetString().Should().Be("email_match");
    }

    [Fact]
    public async Task PostGoogle_OutlookHasAccount_LinksAndSignsInToIt()
    {
        var mailer = new CapturingLinkMailer();
        using var host = Host(mailer);
        var email = $"{Unique("ol")}@outlook.com";
        var userId = await SeedAccountAsync(host, email);

        var response = await GoogleAsync(host, Unique("g"), email.ToUpperInvariant());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var data = await DataAsync(response);
        (data.GetProperty("user_id").GetGuid(), data.GetProperty("linked_existing").GetBoolean()).Should().Be((userId, true));
        mailer.Notices.Should().ContainSingle().Which.Should().Be((email, "google"));
    }

    [Theory]
    [InlineData(true, HttpStatusCode.OK)]
    [InlineData(false, HttpStatusCode.Conflict)]
    public async Task PostApple_SharedICloudHasAccount_AutoLinkSwitchDecides(bool autoLink, HttpStatusCode expected)
    {
        var mailer = new CapturingLinkMailer();
        var audit = new RecordingAuditLogWriter();
        using var host = Host(mailer, audit: audit, autoLink: autoLink);
        var email = $"{Unique("ic")}@icloud.com";
        var userId = await SeedAccountAsync(host, email);
        var sub = Unique("a");

        var response = await AppleAsync(host, sub, email);

        response.StatusCode.Should().Be(expected);
        if (autoLink)
        {
            var data = await DataAsync(response);
            (data.GetProperty("user_id").GetGuid(), data.GetProperty("is_new_user").GetBoolean(), data.GetProperty("linked_existing").GetBoolean())
                .Should().Be((userId, false, true));
            (await IdentitiesAsync(host)).Single(i => i.ProviderSubject == sub).UserId.Should().Be(userId);
            mailer.Notices.Should().ContainSingle().Which.Should().Be((email, "apple"));
            audit.ShouldHaveOnly(userId, "SocialLink.AutoLinked", "apple", "success", email, sub);
        }
        else
        {
            (await LinkOfferAsync(response)).GetProperty("provider").GetString().Should().Be("apple");
            mailer.Notices.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task PostGoogle_WorkspaceAddressHasAccount_Links()
    {
        var mailer = new CapturingLinkMailer();
        using var host = Host(mailer);
        var email = $"{Unique("ws")}@clinic.example";
        var userId = await SeedAccountAsync(host, email);

        var response = await host.CreateClient().PostAsJsonAsync("/auth/google", new
        {
            id_token = $"{Unique("g")}|{email}|clinic.example",
            device_id = Guid.NewGuid(),
            device_label = "test",
            country_code = "EG",
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await DataAsync(response)).GetProperty("user_id").GetGuid().Should().Be(userId);
    }

    [Fact]
    public async Task CodeThenVerify_LinksGoogleToExistingAccountAndSignsIn()
    {
        var mailer = new CapturingLinkMailer();
        using var host = Host(mailer);
        var email = $"{Unique("link")}@example.test";
        var userId = await SeedAccountAsync(host, email);
        var sub = Unique("g");
        var ticket = (await LinkOfferAsync(await GoogleAsync(host, sub, email))).GetProperty("ticket").GetString()!;

        var code = await CodeAsync(host, ticket);
        code.StatusCode.Should().Be(HttpStatusCode.OK);
        (await DataAsync(code)).GetProperty("expires_in_seconds").GetInt32().Should().BeInRange(1, 600);
        mailer.Codes.Should().ContainSingle().Which.Email.Should().Be(email);

        var verify = await VerifyAsync(host, ticket, mailer.Codes[0].Code);

        verify.StatusCode.Should().Be(HttpStatusCode.OK);
        var data = await DataAsync(verify);
        data.GetProperty("user_id").GetGuid().Should().Be(userId);
        data.GetProperty("is_new_user").GetBoolean().Should().BeFalse();
        data.GetProperty("access_token").GetString().Should().NotBeNullOrWhiteSpace();
        (await IdentitiesAsync(host)).Should().ContainSingle(i => i.ProviderSubject == sub).Which.UserId.Should().Be(userId);
        mailer.Notices.Should().ContainSingle().Which.Should().Be((email, "google"));

        // Google now signs straight in to the same account.
        var again = await GoogleAsync(host, sub, email);
        again.StatusCode.Should().Be(HttpStatusCode.OK);
        (await DataAsync(again)).GetProperty("user_id").GetGuid().Should().Be(userId);
    }

    [Fact]
    public async Task Verify_TicketUsedOnce_SecondVerifyIs410()
    {
        var mailer = new CapturingLinkMailer();
        using var host = Host(mailer);
        var email = $"{Unique("once")}@example.test";
        await SeedAccountAsync(host, email);
        var ticket = (await LinkOfferAsync(await GoogleAsync(host, Unique("g"), email))).GetProperty("ticket").GetString()!;
        await CodeAsync(host, ticket);
        (await VerifyAsync(host, ticket, mailer.Codes[0].Code)).StatusCode.Should().Be(HttpStatusCode.OK);

        var replay = await VerifyAsync(host, ticket, mailer.Codes[0].Code);

        replay.StatusCode.Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task Verify_WrongCodes_CountDownThenPauseLinkingToThatAccount()
    {
        var mailer = new CapturingLinkMailer();
        using var host = Host(mailer);
        var email = $"{Unique("wrong")}@example.test";
        await SeedAccountAsync(host, email);
        var ticket = (await LinkOfferAsync(await GoogleAsync(host, Unique("g"), email))).GetProperty("ticket").GetString()!;
        await CodeAsync(host, ticket);
        var wrong = WrongCode(mailer.Codes[0].Code);

        var first = await VerifyAsync(host, ticket, wrong);
        var second = await VerifyAsync(host, ticket, wrong);
        var third = await VerifyAsync(host, ticket, wrong);

        first.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using (var json = JsonDocument.Parse(await first.Content.ReadAsStringAsync()))
        {
            json.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("InvalidCode");
            json.RootElement.GetProperty("error").GetProperty("attempts_left").GetInt32().Should().Be(2);
        }
        second.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        third.StatusCode.Should().Be((HttpStatusCode)423);
        third.Headers.Contains("Retry-After").Should().BeTrue();

        // A fresh Google sign-in does not buy fresh tries for the same account.
        var next = (await LinkOfferAsync(await GoogleAsync(host, Unique("g"), email))).GetProperty("ticket").GetString()!;
        (await CodeAsync(host, next)).StatusCode.Should().Be((HttpStatusCode)423);
    }

    [Fact]
    public async Task Code_ResendInsideGap_Is429WithRetryAfter()
    {
        var mailer = new CapturingLinkMailer();
        using var host = Host(mailer);
        var email = $"{Unique("resend")}@example.test";
        await SeedAccountAsync(host, email);
        var ticket = (await LinkOfferAsync(await GoogleAsync(host, Unique("g"), email))).GetProperty("ticket").GetString()!;
        await CodeAsync(host, ticket);

        var again = await CodeAsync(host, ticket);

        again.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        again.Headers.RetryAfter.Should().NotBeNull();
        mailer.Codes.Should().ContainSingle();
    }

    [Fact]
    public async Task UnknownTicket_Is410OnEveryStep()
    {
        using var host = Host(new CapturingLinkMailer());

        (await CodeAsync(host, "not-a-ticket")).StatusCode.Should().Be(HttpStatusCode.Gone);
        (await VerifyAsync(host, "not-a-ticket", "123456")).StatusCode.Should().Be(HttpStatusCode.Gone);
        (await SeparateAsync(host, "not-a-ticket")).StatusCode.Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task Separate_CreatesNewAccountAndLeavesTheExistingOneAlone()
    {
        var mailer = new CapturingLinkMailer();
        using var host = Host(mailer);
        var email = $"{Unique("separate")}@example.test";
        var userId = await SeedAccountAsync(host, email);
        var sub = Unique("g");
        var ticket = (await LinkOfferAsync(await GoogleAsync(host, sub, email))).GetProperty("ticket").GetString()!;

        var separate = await SeparateAsync(host, ticket);

        separate.StatusCode.Should().Be(HttpStatusCode.OK);
        var data = await DataAsync(separate);
        data.GetProperty("is_new_user").GetBoolean().Should().BeTrue();
        var newId = data.GetProperty("user_id").GetGuid();
        newId.Should().NotBe(userId);
        var identities = await IdentitiesAsync(host);
        identities.Single(i => i.ProviderSubject == sub).UserId.Should().Be(newId);
        identities.Where(i => i.UserId == newId).Select(i => i.Provider).Should().Equal("google");
        identities.Where(i => i.UserId == userId).Select(i => i.Provider).Should().Equal("email");
        (await SeparateAsync(host, ticket)).StatusCode.Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task Separate_WhileSwitchedOff_Is404()
    {
        var mailer = new CapturingLinkMailer();
        var email = $"{Unique("off")}@example.test";
        string ticket;
        using (var on = Host(mailer))
        {
            await SeedAccountAsync(on, email);
            ticket = (await LinkOfferAsync(await GoogleAsync(on, Unique("g"), email))).GetProperty("ticket").GetString()!;
        }
        using var off = Host(mailer, enabled: false);

        (await SeparateAsync(off, ticket)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AccountWithAnotherGoogle_OfferSaysSoAndVerifyReplacesIt()
    {
        var mailer = new CapturingLinkMailer();
        using var host = Host(mailer);
        var email = $"{Unique("two")}@example.test";
        var oldSub = Unique("g-old");
        var userId = await SeedAccountAsync(host, email, UserIdentity.Create(Guid.Empty, "google", oldSub, "layla.h58@gmail.com"));
        var newSub = Unique("g");
        var offer = await LinkOfferAsync(await GoogleAsync(host, newSub, email));

        offer.GetProperty("provider_already_linked").GetBoolean().Should().BeTrue();
        offer.GetProperty("linked_provider_email").GetString().Should().Be("la•••8@gmail.com");
        offer.GetProperty("sign_in_methods").EnumerateArray().Select(e => e.GetString()).Should().Equal("email", "google");

        var ticket = offer.GetProperty("ticket").GetString()!;
        await CodeAsync(host, ticket);
        var verify = await VerifyAsync(host, ticket, mailer.Codes[0].Code);

        verify.StatusCode.Should().Be(HttpStatusCode.OK);
        (await DataAsync(verify)).GetProperty("user_id").GetGuid().Should().Be(userId);
        var google = (await IdentitiesAsync(host)).Where(i => i.UserId == userId && i.Provider == "google").ToList();
        google.Should().ContainSingle().Which.ProviderSubject.Should().Be(newSub);
        var oldGoogle = await GoogleAsync(host, oldSub, "layla.h58@gmail.com");
        oldGoogle.StatusCode.Should().Be(HttpStatusCode.OK);
        (await DataAsync(oldGoogle)).GetProperty("user_id").GetGuid().Should().NotBe(userId,
            "the replaced Google no longer signs in to this account");
    }

    [Fact]
    public async Task PostGoogle_UnverifiedOrUnknownEmail_CreatesAccountAsBefore()
    {
        using var host = Host(new CapturingLinkMailer());

        var response = await GoogleAsync(host, Unique("g"), $"{Unique("new")}@example.test");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await DataAsync(response)).GetProperty("is_new_user").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task PostApple_SharedEmailHasAccount_OffersLink()
    {
        using var host = Host(new CapturingLinkMailer());
        var email = $"{Unique("apple")}@example.test";
        await SeedAccountAsync(host, email);

        var offer = await LinkOfferAsync(await AppleAsync(host, Unique("a"), email));

        offer.GetProperty("reason").GetString().Should().Be("email_match");
        offer.GetProperty("provider").GetString().Should().Be("apple");
    }

    [Fact]
    public async Task PostApple_HideMyEmail_AsksThenLinksToTheAccountTheyName()
    {
        var mailer = new CapturingLinkMailer();
        using var host = Host(mailer);
        var email = $"{Unique("hidden")}@example.test";
        var userId = await SeedAccountAsync(host, email);
        var sub = Unique("a");

        var offer = await LinkOfferAsync(await AppleAsync(host, sub, $"{Unique("r")}@privaterelay.appleid.com", isPrivate: true));
        offer.GetProperty("reason").GetString().Should().Be("hidden_email");
        offer.GetProperty("email").ValueKind.Should().Be(JsonValueKind.Null);
        var ticket = offer.GetProperty("ticket").GetString()!;

        (await CodeAsync(host, ticket, email)).StatusCode.Should().Be(HttpStatusCode.OK);
        var verify = await VerifyAsync(host, ticket, mailer.Codes.Single().Code);

        verify.StatusCode.Should().Be(HttpStatusCode.OK);
        (await DataAsync(verify)).GetProperty("user_id").GetGuid().Should().Be(userId);
        var apple = (await IdentitiesAsync(host)).Single(i => i.ProviderSubject == sub);
        apple.UserId.Should().Be(userId);
        apple.EmailNormalized.Should().EndWith("@privaterelay.appleid.com");
    }

    [Fact]
    public async Task Code_HiddenEmailNamingNoAccount_AnswersTheSameAndSendsNothing()
    {
        var mailer = new CapturingLinkMailer();
        using var host = Host(mailer);
        var ticket = (await LinkOfferAsync(await AppleAsync(host, Unique("a"), null))).GetProperty("ticket").GetString()!;

        var code = await CodeAsync(host, ticket, $"{Unique("nobody")}@example.test");

        code.StatusCode.Should().Be(HttpStatusCode.OK);
        (await DataAsync(code)).GetProperty("expires_in_seconds").GetInt32().Should().BeInRange(1, 600);
        mailer.Codes.Should().BeEmpty();
        (await VerifyAsync(host, ticket, "123456")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Code_HiddenEmailWithoutAddress_Is400InvalidEmail()
    {
        using var host = Host(new CapturingLinkMailer());
        var ticket = (await LinkOfferAsync(await AppleAsync(host, Unique("a"), null))).GetProperty("ticket").GetString()!;

        var code = await CodeAsync(host, ticket);

        code.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Code_MatchedTicketIgnoresATypedAddress()
    {
        var mailer = new CapturingLinkMailer();
        using var host = Host(mailer);
        var email = $"{Unique("fixed")}@example.test";
        await SeedAccountAsync(host, email);
        var other = $"{Unique("other")}@example.test";
        await SeedAccountAsync(host, other);
        var ticket = (await LinkOfferAsync(await GoogleAsync(host, Unique("g"), email))).GetProperty("ticket").GetString()!;

        await CodeAsync(host, ticket, other);

        mailer.Codes.Should().ContainSingle().Which.Email.Should().Be(email);
    }

    public sealed class CapturingLinkMailer : ISocialLinkMailer
    {
        public List<(string Email, string Code)> Codes { get; } = [];
        public List<(string Email, string Provider)> Notices { get; } = [];

        public Task<OtpDelivery> SendCodeAsync(string email, string code, string provider, string? language, CancellationToken ct)
        {
            lock (Codes) Codes.Add((email, code));
            return Task.FromResult(OtpDelivery.Sent);
        }

        public Task SendLinkedNoticeAsync(string email, string provider, string? language, string? deviceLabel, bool replaced, CancellationToken ct, string? timeZone = null)
        {
            lock (Notices) Notices.Add((email, provider));
            return Task.CompletedTask;
        }
    }

    /// <summary>Reads the ID token as <c>sub|email|hd</c>; any address is verified.</summary>
    private sealed class PipeGoogleValidator(IConfiguration configuration, ILogger<GoogleOidcValidator> logger)
        : GoogleOidcValidator(configuration, logger)
    {
        public override Task<GoogleTokenPayload?> ValidateAsync(string idToken, CancellationToken ct)
        {
            var parts = idToken.Split('|');
            var email = parts.Length > 1 && parts[1].Length > 0 ? parts[1] : null;
            var hd = parts.Length > 2 && parts[2].Length > 0 ? parts[2] : null;
            return Task.FromResult<GoogleTokenPayload?>(new GoogleTokenPayload(parts[0], email, email is not null, HostedDomain: hd));
        }
    }

    /// <summary>Reads the ID token as <c>sub|email|private</c>, bound to <see cref="RawNonce"/>.</summary>
    private sealed class PipeAppleValidator(
        IConfiguration configuration,
        IHttpClientFactory httpClientFactory,
        HybridCache cache,
        ILogger<AppleOidcValidator> logger)
        : AppleOidcValidator(configuration, httpClientFactory, cache, logger)
    {
        private static readonly string NonceHash =
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(RawNonce))).ToLowerInvariant();

        public override Task<AppleTokenPayload?> ValidateAsync(string idToken, CancellationToken ct)
        {
            var parts = idToken.Split('|');
            var email = parts.Length > 1 && parts[1].Length > 0 ? parts[1] : null;
            var isPrivate = parts.Length > 2 && parts[2] == "private";
            return Task.FromResult<AppleTokenPayload?>(new AppleTokenPayload(parts[0], email, email is not null, isPrivate, NonceHash));
        }
    }
}
