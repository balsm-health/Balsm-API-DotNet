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

namespace Balsm.E2E.Tests.AccountLink;

/// <summary>
/// Every path of "link Google/Apple to an existing account at sign-in", over
/// HTTP only: <c>POST /auth/google|apple</c>, then <c>/auth/social/link/code</c>,
/// <c>/verify</c> or <c>/separate</c>. The database and the captured emails are
/// read only to assert, and written only to move the clock (ticket expiry, the
/// resend gap). Each test gets its own host so the per-IP sign-in bucket starts
/// empty. Fake validators read the ID token as
/// <c>sub|email|hd|unverified|given|family</c> (Google) and <c>sub|email|private|unverified</c> (Apple).
/// </summary>
public sealed class AccountLinkE2ETests(E2EWebAppFactory factory) : IClassFixture<E2EWebAppFactory>
{
    private const string RawNonce = "e2e-link-nonce";

    private Rig NewRig(bool enabled = true, bool? autoLink = null)
    {
        var mailer = new CapturingLinkMailer();
        var host = factory.WithWebHostBuilder(b =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["SocialSignIn:Enabled"] = enabled ? "true" : "false",
                ["Google:ClientId"] = "e2e.apps.googleusercontent.com",
                ["Apple:ClientId"] = "app.balsm.e2e",
            };
            if (autoLink is { } on) settings["SocialSignIn:AutoLinkVerifiedConsumerEmail"] = on ? "true" : "false";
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
            });
        });
        return new Rig(host, mailer);
    }

    private sealed record Rig(WebApplicationFactory<Program> Host, CapturingLinkMailer Mailer) : IDisposable
    {
        public void Dispose() => Host.Dispose();
    }

    private static string Unique(string prefix) => $"{prefix}{Guid.NewGuid():N}"[..(prefix.Length + 12)];

    private static async Task<Guid> SeedAccountAsync(
        Rig rig, string email, string? password = null, string? firstName = null, params (string Provider, string Sub, string? Email)[] social)
    {
        using var scope = rig.Host.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var accountDb = sp.GetRequiredService<AccountDbContext>();
        var account = UserAccount.Create(countryCode: "EG", preferredLanguage: "en");
        if (firstName is not null) account.UpdateProfile(firstName: firstName, lastName: "Existing");
        accountDb.UserAccounts.Add(account);
        await accountDb.SaveChangesAsync();
        var authDb = sp.GetRequiredService<AuthDbContext>();
        var identity = UserIdentity.CreateEmail(account.Id, email);
        identity.ConfirmEmail(DateTime.UtcNow);
        if (password is not null) identity.SetPasswordHash(sp.GetRequiredService<PasswordHasher>().Hash(password));
        authDb.UserIdentities.Add(identity);
        foreach (var (provider, sub, socialEmail) in social)
            authDb.UserIdentities.Add(UserIdentity.Create(account.Id, provider, sub, socialEmail));
        await authDb.SaveChangesAsync();
        return account.Id;
    }

    private static Task<HttpResponseMessage> GoogleAsync(
        Rig rig, string sub, string? email, string? hd = null, bool verified = true,
        string? given = null, string? family = null, string deviceLabel = "e2e", string? timeZone = null) =>
        rig.Host.CreateClient().PostAsJsonAsync("/auth/google", new
        {
            id_token = $"{sub}|{email}|{hd}|{(verified ? "" : "unverified")}|{given}|{family}",
            device_id = Guid.NewGuid(),
            device_label = deviceLabel,
            country_code = "EG",
            time_zone = timeZone,
        });

    private static Task<HttpResponseMessage> AppleAsync(
        Rig rig, string sub, string? email, bool isPrivate = false, bool verified = true,
        string? given = null, string? family = null, string deviceLabel = "e2e", string? timeZone = null) =>
        rig.Host.CreateClient().PostAsJsonAsync("/auth/apple", new
        {
            id_token = $"{sub}|{email}|{(isPrivate ? "private" : "")}|{(verified ? "" : "unverified")}",
            device_id = Guid.NewGuid(),
            device_label = deviceLabel,
            country_code = "EG",
            nonce = RawNonce,
            given_name = given,
            family_name = family,
            time_zone = timeZone,
        });

    private static Task<HttpResponseMessage> CodeAsync(Rig rig, string ticket, string? email = null) =>
        rig.Host.CreateClient().PostAsJsonAsync("/auth/social/link/code", new { ticket, email, language = "en" });

    private static Task<HttpResponseMessage> VerifyAsync(Rig rig, string ticket, string code, string deviceLabel = "e2e", string? timeZone = null) =>
        rig.Host.CreateClient().PostAsJsonAsync("/auth/social/link/verify",
            new { ticket, code, device_id = Guid.NewGuid(), device_label = deviceLabel, time_zone = timeZone });

    private static Task<HttpResponseMessage> SeparateAsync(Rig rig, string ticket) =>
        rig.Host.CreateClient().PostAsJsonAsync("/auth/social/link/separate",
            new { ticket, device_id = Guid.NewGuid(), device_label = "e2e" });

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, body);
        using var json = JsonDocument.Parse(body);
        return json.RootElement.Clone();
    }

    private static async Task<JsonElement> SessionAsync(HttpResponseMessage response) =>
        (await JsonAsync(response, HttpStatusCode.OK)).GetProperty("data");

    private static async Task<JsonElement> OfferAsync(HttpResponseMessage response)
    {
        var error = (await JsonAsync(response, HttpStatusCode.Conflict)).GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("AccountLinkRequired");
        return error.GetProperty("link");
    }

    private static async Task<string> TicketAsync(HttpResponseMessage response) =>
        (await OfferAsync(response)).GetProperty("ticket").GetString()!;

    /// Sends the code for <paramref name="ticket"/> and verifies it: the linked session.
    private static async Task<JsonElement> LinkAsync(Rig rig, string ticket, string? email = null, string deviceLabel = "e2e", string? timeZone = null)
    {
        (await CodeAsync(rig, ticket, email)).StatusCode.Should().Be(HttpStatusCode.OK);
        return await SessionAsync(await VerifyAsync(rig, ticket, rig.Mailer.Codes[^1].Code, deviceLabel, timeZone));
    }

    private static async Task<List<UserIdentity>> IdentitiesAsync(Rig rig, Guid userId)
    {
        using var scope = rig.Host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AuthDbContext>().UserIdentities.AsNoTracking()
            .Where(i => i.UserId == userId).ToListAsync();
    }

    private static async Task<UserIdentity?> IdentityAsync(Rig rig, string provider, string sub)
    {
        using var scope = rig.Host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AuthDbContext>().UserIdentities.AsNoTracking()
            .SingleOrDefaultAsync(i => i.Provider == provider && i.ProviderSubject == sub);
    }

    private static async Task<UserAccount> AccountAsync(Rig rig, Guid userId)
    {
        using var scope = rig.Host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AccountDbContext>().UserAccounts.AsNoTracking().SingleAsync(a => a.Id == userId);
    }

    /// Moves the clock for the ticket(s) through the database instead of sleeping.
    private static async Task ShiftTicketsAsync(Rig rig, Guid targetUserId, DateTime? expiresAt = null, DateTime? codeSentAt = null)
    {
        using var scope = rig.Host.Services.CreateScope();
        var tickets = scope.ServiceProvider.GetRequiredService<AuthDbContext>().SocialLinkTickets.Where(t => t.TargetUserId == targetUserId);
        if (expiresAt is { } e) await tickets.ExecuteUpdateAsync(s => s.SetProperty(t => t.ExpiresAt, e));
        if (codeSentAt is { } c) await tickets.ExecuteUpdateAsync(s => s.SetProperty(t => t.CodeSentAt, c));
    }

    private static string Methods(JsonElement offer) =>
        string.Join(",", offer.GetProperty("sign_in_methods").EnumerateArray().Select(m => m.GetString()));

    private static string WrongCode(string code) => code == "000000" ? "111111" : "000000";

    [Fact]
    public async Task Google_NewEmail_CreatesAccountWithEmailSignIn()
    {
        using var rig = NewRig();
        var sub = Unique("g");

        var session = await SessionAsync(await GoogleAsync(rig, sub, $"{Unique("new")}@example.test"));

        session.GetProperty("is_new_user").GetBoolean().Should().BeTrue();
        (await IdentitiesAsync(rig, session.GetProperty("user_id").GetGuid())).Select(i => i.Provider)
            .Should().BeEquivalentTo(["google", "email"]);
    }

    [Fact]
    public async Task Google_GmailDotCaseVariantOfNamelessAccount_LinksSeedsNameAndSendsHeadsUp()
    {
        using var rig = NewRig();
        var local = Unique("gm");
        var userId = await SeedAccountAsync(rig, $"{local}@gmail.com");
        var sub = Unique("g");

        var session = await SessionAsync(await GoogleAsync(rig, sub, $"{local[..3].ToUpperInvariant()}.{local[3..]}@GMAIL.com",
            given: "Jane", family: "Doe", deviceLabel: "Pixel 9", timeZone: "Africa/Cairo"));

        session.GetProperty("user_id").GetGuid().Should().Be(userId);
        session.GetProperty("is_new_user").GetBoolean().Should().BeFalse();
        session.GetProperty("linked_existing").GetBoolean().Should().BeTrue();
        (await IdentityAsync(rig, "google", sub))!.UserId.Should().Be(userId);
        var account = await AccountAsync(rig, userId);
        (account.FirstName, account.LastName).Should().Be(("Jane", "Doe"));
        rig.Mailer.Notices.Should().ContainSingle().Which.Should().Be(
            new LinkedNotice($"{local}@gmail.com", "google", "Pixel 9", false, "Africa/Cairo"));
        rig.Mailer.Codes.Should().BeEmpty();
    }

    [Fact]
    public async Task Google_GmailOfNamedAccount_LinksWithoutReplacingTheName()
    {
        using var rig = NewRig();
        var local = Unique("gm");
        var userId = await SeedAccountAsync(rig, $"{local}@gmail.com", firstName: "Mona");

        var session = await SessionAsync(await GoogleAsync(rig, Unique("g"), $"{local}@gmail.com", given: "Jane", family: "Doe"));

        session.GetProperty("linked_existing").GetBoolean().Should().BeTrue();
        var account = await AccountAsync(rig, userId);
        (account.FirstName, account.LastName).Should().Be(("Mona", "Existing"));
    }

    [Fact]
    public async Task Google_WorkspaceAddressWithMatchingHd_AutoLinks()
    {
        using var rig = NewRig();
        var email = $"{Unique("ws")}@clinic.example";
        var userId = await SeedAccountAsync(rig, email);

        var session = await SessionAsync(await GoogleAsync(rig, Unique("g"), email, hd: "clinic.example"));

        session.GetProperty("user_id").GetGuid().Should().Be(userId);
        session.GetProperty("linked_existing").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Google_WorkspaceAddressWithOtherHd_OffersLink()
    {
        using var rig = NewRig();
        var email = $"{Unique("ws")}@clinic.example";
        await SeedAccountAsync(rig, email);
        var sub = Unique("g");

        var offer = await OfferAsync(await GoogleAsync(rig, sub, email, hd: "other.example"));

        offer.GetProperty("reason").GetString().Should().Be("email_match");
        (await IdentityAsync(rig, "google", sub)).Should().BeNull();
    }

    [Fact]
    public async Task Google_NonGmailMatch_OffersThenCodeLinksThenPlainSignIn()
    {
        using var rig = NewRig();
        var email = $"{Unique("match")}@example.test";
        var userId = await SeedAccountAsync(rig, email, password: "Correct-Horse-9");
        var sub = Unique("g");

        var offer = await OfferAsync(await GoogleAsync(rig, sub, email.ToUpperInvariant()));
        var linked = await LinkAsync(rig, offer.GetProperty("ticket").GetString()!);
        var again = await SessionAsync(await GoogleAsync(rig, sub, email));

        offer.GetProperty("reason").GetString().Should().Be("email_match");
        offer.GetProperty("provider").GetString().Should().Be("google");
        offer.GetProperty("email").GetString().Should().Be(email);
        offer.GetProperty("account_since").GetString().Should().Be(DateTime.UtcNow.ToString("yyyy-MM"));
        Methods(offer).Should().Be("email");
        offer.GetProperty("has_password").GetBoolean().Should().BeTrue();
        offer.GetProperty("provider_already_linked").GetBoolean().Should().BeFalse();
        offer.GetProperty("linked_provider_email").ValueKind.Should().Be(JsonValueKind.Null);
        offer.GetProperty("expires_in_seconds").GetInt32().Should().Be(600);
        offer.GetProperty("ticket").GetString().Should().NotBeNullOrWhiteSpace();
        rig.Mailer.Codes.Should().ContainSingle().Which.Email.Should().Be(email);
        linked.GetProperty("user_id").GetGuid().Should().Be(userId);
        linked.GetProperty("is_new_user").GetBoolean().Should().BeFalse();
        (await IdentityAsync(rig, "google", sub))!.UserId.Should().Be(userId);
        rig.Mailer.Notices.Should().ContainSingle().Which.Replaced.Should().BeFalse();
        again.GetProperty("user_id").GetGuid().Should().Be(userId);
        again.GetProperty("linked_existing").GetBoolean().Should().BeFalse();
        rig.Mailer.Codes.Should().ContainSingle();
    }

    [Fact]
    public async Task Google_AccountHasOtherGoogle_CodeReplacesItAndOldGoogleStartsAFreshAccount()
    {
        using var rig = NewRig();
        var email = $"{Unique("two")}@example.test";
        var oldSub = Unique("old");
        var oldEmail = $"{Unique("og")}@gmail.com";
        var userId = await SeedAccountAsync(rig, email, social: ("google", oldSub, oldEmail));
        var newSub = Unique("g");

        var offer = await OfferAsync(await GoogleAsync(rig, newSub, email));
        var linked = await LinkAsync(rig, offer.GetProperty("ticket").GetString()!);
        var oldSignIn = await SessionAsync(await GoogleAsync(rig, oldSub, oldEmail));

        offer.GetProperty("provider_already_linked").GetBoolean().Should().BeTrue();
        offer.GetProperty("linked_provider_email").GetString().Should().Be($"{oldEmail[..2]}•••{oldEmail[oldEmail.IndexOf('@') - 1]}@gmail.com");
        Methods(offer).Should().Be("email,google");
        linked.GetProperty("user_id").GetGuid().Should().Be(userId);
        (await IdentitiesAsync(rig, userId)).Where(i => i.Provider == "google").Select(i => i.ProviderSubject)
            .Should().Equal(newSub);
        rig.Mailer.Notices.Should().ContainSingle().Which.Replaced.Should().BeTrue();
        oldSignIn.GetProperty("is_new_user").GetBoolean().Should().BeTrue();
        oldSignIn.GetProperty("user_id").GetGuid().Should().NotBe(userId);
    }

    [Fact]
    public async Task Google_GmailMatchButAccountHasOtherGoogle_IsHeldBackThenReplaced()
    {
        using var rig = NewRig();
        var email = $"{Unique("gm")}@gmail.com";
        var oldSub = Unique("old");
        var userId = await SeedAccountAsync(rig, email, social: ("google", oldSub, $"{Unique("og")}@gmail.com"));
        var newSub = Unique("g");

        var offer = await OfferAsync(await GoogleAsync(rig, newSub, email));
        var heldBack = await IdentityAsync(rig, "google", newSub);
        var linked = await LinkAsync(rig, offer.GetProperty("ticket").GetString()!);

        offer.GetProperty("provider_already_linked").GetBoolean().Should().BeTrue();
        heldBack.Should().BeNull();
        linked.GetProperty("user_id").GetGuid().Should().Be(userId);
        (await IdentityAsync(rig, "google", oldSub)).Should().BeNull();
        (await IdentityAsync(rig, "google", newSub))!.UserId.Should().Be(userId);
        rig.Mailer.Notices.Should().ContainSingle().Which.Replaced.Should().BeTrue();
    }

    [Fact]
    public async Task Apple_SharedEmailMatch_OffersThenCodeLinksWithConsentStamped()
    {
        using var rig = NewRig();
        var email = $"{Unique("ap")}@example.test";
        var userId = await SeedAccountAsync(rig, email);
        var sub = Unique("a");

        var offer = await OfferAsync(await AppleAsync(rig, sub, email));
        var linked = await LinkAsync(rig, offer.GetProperty("ticket").GetString()!);

        offer.GetProperty("reason").GetString().Should().Be("email_match");
        offer.GetProperty("provider").GetString().Should().Be("apple");
        linked.GetProperty("user_id").GetGuid().Should().Be(userId);
        var apple = (await IdentityAsync(rig, "apple", sub))!;
        apple.UserId.Should().Be(userId);
        apple.AppleConsentAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Google_OutlookMatch_AutoLinksAndSendsHeadsUp()
    {
        using var rig = NewRig();
        var email = $"{Unique("ol")}@outlook.com";
        var userId = await SeedAccountAsync(rig, email);
        var sub = Unique("g");

        var session = await SessionAsync(await GoogleAsync(rig, sub, email.ToUpperInvariant(), deviceLabel: "Pixel 9"));

        (session.GetProperty("user_id").GetGuid(), session.GetProperty("linked_existing").GetBoolean()).Should().Be((userId, true));
        (await IdentityAsync(rig, "google", sub))!.UserId.Should().Be(userId);
        rig.Mailer.Notices.Should().ContainSingle().Which.Should().Be(new LinkedNotice(email, "google", "Pixel 9", false, null));
        rig.Mailer.Codes.Should().BeEmpty();
    }

    [Fact]
    public async Task Google_OutlookMatchWithAutoLinkOff_OffersLink()
    {
        using var rig = NewRig(autoLink: false);
        var email = $"{Unique("ol")}@outlook.com";
        await SeedAccountAsync(rig, email);
        var sub = Unique("g");

        var offer = await OfferAsync(await GoogleAsync(rig, sub, email));

        offer.GetProperty("reason").GetString().Should().Be("email_match");
        (await IdentityAsync(rig, "google", sub)).Should().BeNull();
    }

    [Fact]
    public async Task Apple_SharedICloudOfNamelessAccount_AutoLinksSeedsNameAndSendsHeadsUp()
    {
        using var rig = NewRig();
        var email = $"{Unique("ic")}@icloud.com";
        var userId = await SeedAccountAsync(rig, email);
        var sub = Unique("a");

        var session = await SessionAsync(await AppleAsync(rig, sub, email,
            given: "Jane", family: "Doe", deviceLabel: "iPhone 16", timeZone: "Africa/Cairo"));

        session.GetProperty("user_id").GetGuid().Should().Be(userId);
        session.GetProperty("is_new_user").GetBoolean().Should().BeFalse();
        session.GetProperty("linked_existing").GetBoolean().Should().BeTrue();
        var apple = (await IdentityAsync(rig, "apple", sub))!;
        (apple.UserId, apple.AppleConsentAt is not null).Should().Be((userId, true));
        var account = await AccountAsync(rig, userId);
        (account.FirstName, account.LastName).Should().Be(("Jane", "Doe"));
        rig.Mailer.Notices.Should().ContainSingle().Which.Should().Be(
            new LinkedNotice(email, "apple", "iPhone 16", false, "Africa/Cairo"));
        rig.Mailer.Codes.Should().BeEmpty();
    }

    [Fact]
    public async Task Apple_SharedGmailOfNamedAccount_AutoLinksWithoutReplacingTheName()
    {
        using var rig = NewRig();
        var local = Unique("gm");
        var userId = await SeedAccountAsync(rig, $"{local}@gmail.com", firstName: "Mona");

        var session = await SessionAsync(await AppleAsync(rig, Unique("a"), $"{local[..3]}.{local[3..]}@gmail.com", given: "Jane", family: "Doe"));

        (session.GetProperty("user_id").GetGuid(), session.GetProperty("linked_existing").GetBoolean()).Should().Be((userId, true));
        var account = await AccountAsync(rig, userId);
        (account.FirstName, account.LastName).Should().Be(("Mona", "Existing"));
    }

    [Fact]
    public async Task Apple_ConsumerMatchWithAutoLinkOff_OffersLink()
    {
        using var rig = NewRig(autoLink: false);
        var email = $"{Unique("ic")}@icloud.com";
        await SeedAccountAsync(rig, email);
        var sub = Unique("a");

        var offer = await OfferAsync(await AppleAsync(rig, sub, email));

        (offer.GetProperty("reason").GetString(), offer.GetProperty("provider").GetString()).Should().Be(("email_match", "apple"));
        (await IdentityAsync(rig, "apple", sub)).Should().BeNull();
    }

    [Fact]
    public async Task Apple_UnverifiedConsumerMatch_OffersLink()
    {
        using var rig = NewRig();
        var email = $"{Unique("ic")}@icloud.com";
        await SeedAccountAsync(rig, email);

        var offer = await OfferAsync(await AppleAsync(rig, Unique("a"), email, verified: false));

        offer.GetProperty("reason").GetString().Should().Be("email_match");
        rig.Mailer.Notices.Should().BeEmpty();
    }

    [Fact]
    public async Task Apple_ConsumerMatchButAccountHasOtherApple_IsHeldBackThenReplaced()
    {
        using var rig = NewRig();
        var email = $"{Unique("ic")}@icloud.com";
        var oldSub = Unique("a-old");
        var userId = await SeedAccountAsync(rig, email, social: ("apple", oldSub, $"{Unique("r")}@privaterelay.appleid.com"));
        var sub = Unique("a");

        var offer = await OfferAsync(await AppleAsync(rig, sub, email));
        offer.GetProperty("provider_already_linked").GetBoolean().Should().BeTrue();
        var linked = await LinkAsync(rig, offer.GetProperty("ticket").GetString()!);

        linked.GetProperty("user_id").GetGuid().Should().Be(userId);
        (await IdentityAsync(rig, "apple", sub))!.UserId.Should().Be(userId);
        (await IdentityAsync(rig, "apple", oldSub)).Should().BeNull();
    }

    [Fact]
    public async Task Apple_SharedEmailWithoutAccount_CreatesAccount()
    {
        using var rig = NewRig();

        var session = await SessionAsync(await AppleAsync(rig, Unique("a"), $"{Unique("ap")}@example.test"));

        session.GetProperty("is_new_user").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Apple_RelayEmail_HiddenOfferThenSeparateCreatesNewAccount()
    {
        using var rig = NewRig();
        var sub = Unique("a");

        var offer = await OfferAsync(await AppleAsync(rig, sub, $"{Unique("r")}@privaterelay.appleid.com", isPrivate: true));
        var session = await SessionAsync(await SeparateAsync(rig, offer.GetProperty("ticket").GetString()!));

        offer.GetProperty("reason").GetString().Should().Be("hidden_email");
        offer.GetProperty("email").ValueKind.Should().Be(JsonValueKind.Null);
        session.GetProperty("is_new_user").GetBoolean().Should().BeTrue();
        (await IdentityAsync(rig, "apple", sub))!.UserId.Should().Be(session.GetProperty("user_id").GetGuid());
    }

    [Fact]
    public async Task Apple_NoEmail_HaveAccountWithNamedEmail_CodeLinks()
    {
        using var rig = NewRig();
        var email = $"{Unique("hid")}@example.test";
        var userId = await SeedAccountAsync(rig, email);
        var sub = Unique("a");

        var offer = await OfferAsync(await AppleAsync(rig, sub, null));
        var linked = await LinkAsync(rig, offer.GetProperty("ticket").GetString()!, email: email.ToUpperInvariant());

        offer.GetProperty("reason").GetString().Should().Be("hidden_email");
        rig.Mailer.Codes.Should().ContainSingle().Which.Email.Should().Be(email);
        linked.GetProperty("user_id").GetGuid().Should().Be(userId);
        (await IdentityAsync(rig, "apple", sub))!.UserId.Should().Be(userId);
    }

    [Fact]
    public async Task Apple_Hidden_NamedEmailWithoutAccount_SameAnswerNoEmailAndCodesFail()
    {
        using var rig = NewRig();
        var ticket = await TicketAsync(await AppleAsync(rig, Unique("a"), $"{Unique("r")}@privaterelay.appleid.com", isPrivate: true));

        var code = await JsonAsync(await CodeAsync(rig, ticket, $"{Unique("nobody")}@example.test"), HttpStatusCode.OK);
        var tries = new[]
        {
            await VerifyAsync(rig, ticket, "123456"),
            await VerifyAsync(rig, ticket, "654321"),
            await VerifyAsync(rig, ticket, "111111"),
        };

        code.GetProperty("data").GetProperty("expires_in_seconds").GetInt32().Should().BeInRange(1, 600);
        rig.Mailer.Codes.Should().BeEmpty();
        tries.Select(r => (int)r.StatusCode).Should().Equal(401, 401, 423);
    }

    [Fact]
    public async Task Verify_WrongCodes_CountDownThenPauseLinkingButPasswordSignInWorks()
    {
        using var rig = NewRig();
        var email = $"{Unique("wrong")}@example.test";
        var userId = await SeedAccountAsync(rig, email, password: "Correct-Horse-9");
        var ticket = await TicketAsync(await GoogleAsync(rig, Unique("g"), email));
        await CodeAsync(rig, ticket);
        var wrong = WrongCode(rig.Mailer.Codes[0].Code);

        var first = await JsonAsync(await VerifyAsync(rig, ticket, wrong), HttpStatusCode.Unauthorized);
        var second = await JsonAsync(await VerifyAsync(rig, ticket, wrong), HttpStatusCode.Unauthorized);
        var third = await VerifyAsync(rig, ticket, wrong);
        var fresh = await TicketAsync(await GoogleAsync(rig, Unique("g"), email));
        var freshCode = await CodeAsync(rig, fresh);
        var password = await rig.Host.CreateClient().PostAsJsonAsync("/auth/password/sign-in",
            new { email, password = "Correct-Horse-9", device_id = Guid.NewGuid(), device_label = "e2e" });

        first.GetProperty("error").GetProperty("code").GetString().Should().Be("InvalidCode");
        first.GetProperty("error").GetProperty("attempts_left").GetInt32().Should().Be(2);
        second.GetProperty("error").GetProperty("attempts_left").GetInt32().Should().Be(1);
        third.StatusCode.Should().Be((HttpStatusCode)423);
        third.Headers.Contains("Retry-After").Should().BeTrue();
        freshCode.StatusCode.Should().Be((HttpStatusCode)423);
        (await SessionAsync(password)).GetProperty("user_id").GetGuid().Should().Be(userId);
    }

    [Fact]
    public async Task Code_ResendInsideGap_Is429WithRetryAfter()
    {
        using var rig = NewRig();
        var email = $"{Unique("resend")}@example.test";
        await SeedAccountAsync(rig, email);
        var ticket = await TicketAsync(await GoogleAsync(rig, Unique("g"), email));
        await CodeAsync(rig, ticket);

        var again = await CodeAsync(rig, ticket);

        again.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        again.Headers.RetryAfter!.Delta!.Value.TotalSeconds.Should().BeInRange(1, 30);
        rig.Mailer.Codes.Should().ContainSingle();
    }

    [Fact]
    public async Task Code_SixthSendPastTheGap_Is429()
    {
        using var rig = NewRig();
        var email = $"{Unique("cap")}@example.test";
        var userId = await SeedAccountAsync(rig, email);
        var ticket = await TicketAsync(await GoogleAsync(rig, Unique("g"), email));
        var sends = new List<HttpStatusCode>();
        foreach (var _ in Enumerable.Range(0, 6))
        {
            sends.Add((await CodeAsync(rig, ticket)).StatusCode);
            await ShiftTicketsAsync(rig, userId, codeSentAt: DateTime.UtcNow.AddMinutes(-1));
        }

        sends.Should().Equal(Enumerable.Repeat(HttpStatusCode.OK, 5).Append(HttpStatusCode.TooManyRequests));
        rig.Mailer.Codes.Should().HaveCount(5);
    }

    [Fact]
    public async Task Verify_TicketUsedOnce_SecondVerifyIs410()
    {
        using var rig = NewRig();
        var email = $"{Unique("once")}@example.test";
        await SeedAccountAsync(rig, email);
        var ticket = await TicketAsync(await GoogleAsync(rig, Unique("g"), email));
        await LinkAsync(rig, ticket);

        var second = await VerifyAsync(rig, ticket, rig.Mailer.Codes[^1].Code);

        second.StatusCode.Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task UnknownTicket_Is410OnCodeVerifyAndSeparate()
    {
        using var rig = NewRig();
        var ticket = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        var codes = new[]
        {
            (await CodeAsync(rig, ticket, "someone@example.test")).StatusCode,
            (await VerifyAsync(rig, ticket, "123456")).StatusCode,
            (await SeparateAsync(rig, ticket)).StatusCode,
        };

        codes.Should().AllBeEquivalentTo(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task ExpiredTicket_Is410OnCodeVerifyAndSeparate()
    {
        using var rig = NewRig();
        var email = $"{Unique("exp")}@example.test";
        var userId = await SeedAccountAsync(rig, email);
        var ticket = await TicketAsync(await GoogleAsync(rig, Unique("g"), email));
        await CodeAsync(rig, ticket);
        await ShiftTicketsAsync(rig, userId, expiresAt: DateTime.UtcNow.AddSeconds(-1));

        var codes = new[]
        {
            (await CodeAsync(rig, ticket)).StatusCode,
            (await VerifyAsync(rig, ticket, rig.Mailer.Codes[0].Code)).StatusCode,
            (await SeparateAsync(rig, ticket)).StatusCode,
        };

        codes.Should().AllBeEquivalentTo(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task Separate_LeavesTheExistingAccountUntouched()
    {
        using var rig = NewRig();
        var email = $"{Unique("sep")}@example.test";
        var userId = await SeedAccountAsync(rig, email, social: ("apple", Unique("a"), null));
        var before = (await IdentitiesAsync(rig, userId)).Select(i => (i.Provider, i.ProviderSubject)).ToList();
        var sub = Unique("g");
        var ticket = await TicketAsync(await GoogleAsync(rig, sub, email));

        var session = await SessionAsync(await SeparateAsync(rig, ticket));

        session.GetProperty("is_new_user").GetBoolean().Should().BeTrue();
        session.GetProperty("user_id").GetGuid().Should().NotBe(userId);
        (await IdentityAsync(rig, "google", sub))!.UserId.Should().Be(session.GetProperty("user_id").GetGuid());
        (await IdentitiesAsync(rig, userId)).Select(i => (i.Provider, i.ProviderSubject)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Separate_WhileSwitchedOff_Is404()
    {
        using var on = NewRig();
        var email = $"{Unique("off")}@example.test";
        await SeedAccountAsync(on, email);
        var ticket = await TicketAsync(await GoogleAsync(on, Unique("g"), email));
        using var off = NewRig(enabled: false);

        var response = await SeparateAsync(off, ticket);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Google_UnverifiedEmailMatchingAccount_CreatesNewAccountWithoutLinking()
    {
        using var rig = NewRig();
        var email = $"{Unique("unv")}@gmail.com";
        var userId = await SeedAccountAsync(rig, email);

        var session = await SessionAsync(await GoogleAsync(rig, Unique("g"), email, verified: false));

        session.GetProperty("is_new_user").GetBoolean().Should().BeTrue();
        session.GetProperty("user_id").GetGuid().Should().NotBe(userId);
        (await IdentitiesAsync(rig, userId)).Select(i => i.Provider).Should().Equal("email");
        rig.Mailer.Notices.Should().BeEmpty();
    }

    [Fact]
    public async Task SwitchedOff_NewSubjectIs404_ExistingIdentityStillSignsIn()
    {
        using var on = NewRig();
        var googleSub = Unique("g");
        var existing = await SessionAsync(await GoogleAsync(on, googleSub, $"{Unique("on")}@example.test"));
        using var off = NewRig(enabled: false);

        var google = await GoogleAsync(off, Unique("g"), $"{Unique("x")}@example.test");
        var apple = await AppleAsync(off, Unique("a"), $"{Unique("x")}@example.test");
        var returning = await SessionAsync(await GoogleAsync(off, googleSub, null));

        google.StatusCode.Should().Be(HttpStatusCode.NotFound);
        apple.StatusCode.Should().Be(HttpStatusCode.NotFound);
        returning.GetProperty("user_id").GetGuid().Should().Be(existing.GetProperty("user_id").GetGuid());
    }

    [Fact]
    public async Task Verify_DoubleSubmitWithRightCode_LinksOnce()
    {
        using var rig = NewRig();
        var email = $"{Unique("dbl")}@example.test";
        var userId = await SeedAccountAsync(rig, email);
        var sub = Unique("g");
        var ticket = await TicketAsync(await GoogleAsync(rig, sub, email));
        await CodeAsync(rig, ticket);
        var code = rig.Mailer.Codes[0].Code;

        var responses = await Task.WhenAll(VerifyAsync(rig, ticket, code), VerifyAsync(rig, ticket, code));

        responses.Select(r => r.StatusCode).Should().ContainSingle(s => s == HttpStatusCode.OK);
        responses.Select(r => r.StatusCode).Should().ContainSingle(s => s == HttpStatusCode.Gone || s == HttpStatusCode.Unauthorized);
        (await IdentitiesAsync(rig, userId)).Count(i => i.Provider == "google").Should().Be(1);
        (await IdentityAsync(rig, "google", sub))!.UserId.Should().Be(userId);
    }

    [Fact]
    public async Task Code_MatchedTicketIgnoresATypedAddress()
    {
        using var rig = NewRig();
        var email = $"{Unique("fixed")}@example.test";
        var userId = await SeedAccountAsync(rig, email);
        var other = $"{Unique("other")}@example.test";
        var otherId = await SeedAccountAsync(rig, other);
        var sub = Unique("g");
        var ticket = await TicketAsync(await GoogleAsync(rig, sub, email));

        var linked = await LinkAsync(rig, ticket, email: other);

        rig.Mailer.Codes.Should().ContainSingle().Which.Email.Should().Be(email);
        linked.GetProperty("user_id").GetGuid().Should().Be(userId);
        (await IdentitiesAsync(rig, otherId)).Select(i => i.Provider).Should().Equal("email");
    }

    public sealed record LinkedNotice(string Email, string Provider, string? DeviceLabel, bool Replaced, string? TimeZone);

    public sealed class CapturingLinkMailer : ISocialLinkMailer
    {
        public List<(string Email, string Code)> Codes { get; } = [];
        public List<LinkedNotice> Notices { get; } = [];

        public Task<OtpDelivery> SendCodeAsync(string email, string code, string provider, string? language, CancellationToken ct)
        {
            lock (Codes) Codes.Add((email, code));
            return Task.FromResult(OtpDelivery.Sent);
        }

        public Task SendLinkedNoticeAsync(string email, string provider, string? language, string? deviceLabel, bool replaced, CancellationToken ct, string? timeZone = null)
        {
            lock (Notices) Notices.Add(new LinkedNotice(email, provider, deviceLabel, replaced, timeZone));
            return Task.CompletedTask;
        }
    }

    /// <summary>Reads the ID token as <c>sub|email|hd|unverified|given|family</c>.</summary>
    private sealed class PipeGoogleValidator(IConfiguration configuration, ILogger<GoogleOidcValidator> logger)
        : GoogleOidcValidator(configuration, logger)
    {
        public override Task<GoogleTokenPayload?> ValidateAsync(string idToken, CancellationToken ct)
        {
            var p = idToken.Split('|').Concat(Enumerable.Repeat(string.Empty, 6)).Select(s => s.Length > 0 ? s : null).ToArray();
            return Task.FromResult<GoogleTokenPayload?>(new GoogleTokenPayload(
                p[0]!, p[1], p[1] is not null && p[3] != "unverified", GivenName: p[4], FamilyName: p[5], HostedDomain: p[2]));
        }
    }

    /// <summary>Reads the ID token as <c>sub|email|private|unverified</c>, bound to <see cref="RawNonce"/>.</summary>
    private sealed class PipeAppleValidator(
        IConfiguration configuration, IHttpClientFactory httpClientFactory, HybridCache cache, ILogger<AppleOidcValidator> logger)
        : AppleOidcValidator(configuration, httpClientFactory, cache, logger)
    {
        private static readonly string NonceHash =
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(RawNonce))).ToLowerInvariant();

        public override Task<AppleTokenPayload?> ValidateAsync(string idToken, CancellationToken ct)
        {
            var parts = idToken.Split('|');
            var email = parts.Length > 1 && parts[1].Length > 0 ? parts[1] : null;
            var verified = email is not null && !(parts.Length > 3 && parts[3] == "unverified");
            return Task.FromResult<AppleTokenPayload?>(new AppleTokenPayload(
                parts[0], email, verified, parts.Length > 2 && parts[2] == "private", NonceHash));
        }
    }
}
