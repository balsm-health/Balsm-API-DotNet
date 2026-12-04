using Balsm.Infrastructure.Configuration;
using Microsoft.Extensions.Options;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Balsm.Account.Domain.Entities;
using Balsm.Account.Infrastructure.Data;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Auth.Infrastructure.Services;
using Balsm.Deletion.Infrastructure.Services;
using Balsm.Infrastructure.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Balsm.API.IntegrationTests;

/// <summary>
/// Deletion request over HTTP: re-authentication on intake and immediate,
/// <c>/account/deletion/{status,resend,cancel-pending}</c>, the JSON confirm
/// variant and the emailed cancel link.
/// </summary>
[Collection(nameof(LiteWebAppCollection))]
public sealed class DeletionRequestEndpointTests(LiteWebAppFactory factory)
{
    private const string Password = "correct horse battery";

    private WebApplicationFactory<Program> Host(
        bool confirmByEmail = false, CapturingMailer? mailer = null, string? gracePeriod = null,
        CapturingCodeMailer? codes = null) =>
        factory.WithWebHostBuilder(b =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["Deletion:GracePeriod"] = gracePeriod,
                ["Deletion:ConfirmByEmail"] = confirmByEmail ? "true" : "false",
                ["Deletion:AllowImmediate"] = "true",
                // The boot check wants a sender when confirming by email; the
                // mailer is replaced below, so nothing is sent.
                ["Resend:ApiKey"] = confirmByEmail ? "re_test_dummy" : "",
                ["Otp:LinkBaseUrl"] = "https://api.example.test",
            };
            foreach (var (key, value) in settings) b.UseSetting(key, value);
            // A grace period under 7 days boots only on a Staging (or
            // Development) host, and environment identity is
            // ASPNETCORE_ENVIRONMENT (#28). Switching the test host to Staging
            // would layer appsettings.Production.json over the test databases,
            // so the boot check alone is told it runs on Staging.
            if (gracePeriod is not null)
                b.ConfigureTestServices(s =>
                {
                    s.RemoveAll<IValidateOptions<DeletionOptions>>();
                    s.AddSingleton<IValidateOptions<DeletionOptions>>(new DeletionOptionsValidator(
                        new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Staging" }));
                });
            b.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            if (mailer is not null)
                b.ConfigureTestServices(s =>
                {
                    s.RemoveAll<IDeletionConfirmationMailer>();
                    s.AddSingleton<IDeletionConfirmationMailer>(mailer);
                });
            if (codes is not null)
                b.ConfigureTestServices(s =>
                {
                    s.RemoveAll<IReauthCodeMailer>();
                    s.AddSingleton<IReauthCodeMailer>(codes);
                });
        });

    private static async Task<Guid> SeedAsync(WebApplicationFactory<Program> host, bool withPassword)
    {
        using var scope = host.Services.CreateScope();
        var accountDb = scope.ServiceProvider.GetRequiredService<AccountDbContext>();
        var account = UserAccount.Create("EG", "en");
        accountDb.UserAccounts.Add(account);
        await accountDb.SaveChangesAsync();
        if (withPassword)
        {
            var identity = UserIdentity.CreateEmail(account.Id, $"{account.Id:N}@example.test");
            identity.SetPasswordHash(scope.ServiceProvider.GetRequiredService<PasswordHasher>().Hash(Password));
            var authDb = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
            authDb.UserIdentities.Add(identity);
            await authDb.SaveChangesAsync();
        }

        return account.Id;
    }

    /// An account whose only identity is an email without a password (signs in by code).
    private static async Task<Guid> SeedCodeOnlyEmailAsync(WebApplicationFactory<Program> host)
    {
        using var scope = host.Services.CreateScope();
        var accountDb = scope.ServiceProvider.GetRequiredService<AccountDbContext>();
        var account = UserAccount.Create("EG", "en");
        accountDb.UserAccounts.Add(account);
        await accountDb.SaveChangesAsync();
        var authDb = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
        // Unique per account: the hosts share one database and a mailbox signs in to one account.
        authDb.UserIdentities.Add(UserIdentity.CreateEmail(account.Id, $"m{account.Id:N}@example.test"));
        await authDb.SaveChangesAsync();
        return account.Id;
    }

    private static HttpClient Authed(WebApplicationFactory<Program> host, Guid userId)
    {
        var client = host.CreateClient();
        using var scope = host.Services.CreateScope();
        var token = scope.ServiceProvider.GetRequiredService<JwtService>().IssueAccessToken(userId, "nobody@example.test");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static object WithPassword(string password) => new { reauth = new { method = "password", password } };

    private static async Task<JsonElement> DataAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("data").Clone();
    }

    private static object WithEmailCode(string code) => new { reauth = new { method = "email_code", code } };

    private static async Task<string[]> MethodsAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("error").GetProperty("methods").EnumerateArray()
            .Select(m => m.GetString()!).ToArray();
    }

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("error").GetProperty("code").GetString()!;
    }

    // ── Re-authentication ─────────────────────────────────────────────────

    [Fact]
    public async Task Intake_PasswordAccountWithoutReauth_IsReauthRequired()
    {
        using var host = Host();
        var userId = await SeedAsync(host, withPassword: true);

        var response = await Authed(host, userId).PostAsync("/deletion/intake", content: null);

        (response.StatusCode, await ErrorCodeAsync(response)).Should().Be((HttpStatusCode.Forbidden, "ReauthRequired"));
    }

    [Fact]
    public async Task Intake_WrongPassword_IsReauthFailed()
    {
        using var host = Host();
        var userId = await SeedAsync(host, withPassword: true);

        var response = await Authed(host, userId).PostAsJsonAsync("/deletion/intake", WithPassword("wrong"));

        (response.StatusCode, await ErrorCodeAsync(response)).Should().Be((HttpStatusCode.Forbidden, "ReauthFailed"));
    }

    [Fact]
    public async Task Intake_RightPassword_IsAccepted()
    {
        using var host = Host();
        var userId = await SeedAsync(host, withPassword: true);

        var response = await Authed(host, userId).PostAsJsonAsync("/deletion/intake", WithPassword(Password));

        (response.StatusCode, (await DataAsync(response)).GetProperty("confirmation").GetString())
            .Should().Be((HttpStatusCode.OK, "none"));
    }

    [Fact]
    public async Task Intake_ReauthRequired_ListsPasswordAndEmailCode()
    {
        using var host = Host();
        var userId = await SeedAsync(host, withPassword: true);

        var response = await Authed(host, userId).PostAsync("/deletion/intake", content: null);

        (response.StatusCode, await ErrorCodeAsync(response)).Should().Be((HttpStatusCode.Forbidden, "ReauthRequired"));
        (await MethodsAsync(response)).Should().Equal("password", "email_code");
    }

    [Fact]
    public async Task Intake_CodeOnlyEmailAccount_IsReauthRequiredWithEmailCode()
    {
        using var host = Host();
        var userId = await SeedCodeOnlyEmailAsync(host);

        var response = await Authed(host, userId).PostAsync("/deletion/intake", content: null);

        (response.StatusCode, await ErrorCodeAsync(response)).Should().Be((HttpStatusCode.Forbidden, "ReauthRequired"));
        (await MethodsAsync(response)).Should().Equal("email_code");
    }

    [Fact]
    public async Task Intake_ReauthFailed_CarriesNoMethods()
    {
        using var host = Host();
        var userId = await SeedAsync(host, withPassword: true);

        var response = await Authed(host, userId).PostAsJsonAsync("/deletion/intake", WithPassword("wrong"));

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("error").TryGetProperty("methods", out _).Should().BeFalse();
    }

    // ── Re-authentication by emailed code ─────────────────────────────────

    [Fact]
    public async Task ReauthCode_WithoutToken_IsUnauthorized()
    {
        (await factory.CreateClient().PostAsync("/account/deletion/reauth-code", content: null))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ReauthCode_Sent_ReturnsMaskedAddressAndLifetime()
    {
        var codes = new CapturingCodeMailer();
        using var host = Host(codes: codes);
        var userId = await SeedCodeOnlyEmailAsync(host);
        var client = Authed(host, userId);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("ar-EG");

        var response = await client.PostAsync("/account/deletion/reauth-code", content: null);
        var data = await DataAsync(response);

        (response.StatusCode, data.GetProperty("sent_to").GetString(), data.GetProperty("expires_in_seconds").GetInt32())
            .Should().Be((HttpStatusCode.OK, "m***@e***.test", 600));
        (codes.Last.Email, codes.Last.Language).Should().Be(($"m{userId:N}@example.test", "ar-EG"));
    }

    [Fact]
    public async Task ReauthCode_DeviceOnlyAccount_IsNoEmailOnFile()
    {
        using var host = Host(codes: new CapturingCodeMailer());
        var userId = await SeedAsync(host, withPassword: false);

        var response = await Authed(host, userId).PostAsync("/account/deletion/reauth-code", content: null);

        (response.StatusCode, await ErrorCodeAsync(response)).Should().Be((HttpStatusCode.NotFound, "NoEmailOnFile"));
    }

    [Fact]
    public async Task ReauthCode_FourthWithinFifteenMinutes_IsRateLimited()
    {
        using var host = Host(codes: new CapturingCodeMailer());
        var userId = await SeedCodeOnlyEmailAsync(host);
        var client = Authed(host, userId);
        for (var i = 0; i < 3; i++)
            (await client.PostAsync("/account/deletion/reauth-code", content: null)).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await client.PostAsync("/account/deletion/reauth-code", content: null);

        (response.StatusCode, response.Headers.Contains("Retry-After")).Should().Be((HttpStatusCode.TooManyRequests, true));
    }

    [Fact]
    public async Task Intake_RightEmailCode_IsAcceptedOnce()
    {
        var codes = new CapturingCodeMailer();
        using var host = Host(codes: codes);
        var userId = await SeedCodeOnlyEmailAsync(host);
        var client = Authed(host, userId);
        await client.PostAsync("/account/deletion/reauth-code", content: null);

        var accepted = await client.PostAsJsonAsync("/deletion/intake", WithEmailCode(codes.Last.Code));
        await client.PostAsync("/deletion/cancel", content: null);
        var reused = await client.PostAsJsonAsync("/deletion/intake", WithEmailCode(codes.Last.Code));

        (accepted.StatusCode, reused.StatusCode, await ErrorCodeAsync(reused))
            .Should().Be((HttpStatusCode.OK, HttpStatusCode.Forbidden, "ReauthFailed"));
    }

    [Fact]
    public async Task Intake_WrongEmailCodes_CountTowardsTheFailureLimit()
    {
        var codes = new CapturingCodeMailer();
        using var host = Host(codes: codes);
        var userId = await SeedCodeOnlyEmailAsync(host);
        var client = Authed(host, userId);
        await client.PostAsync("/account/deletion/reauth-code", content: null);
        var wrong = codes.Last.Code == "000000" ? "111111" : "000000";
        for (var i = 0; i < 5; i++) await client.PostAsJsonAsync("/deletion/intake", WithEmailCode(wrong));

        var response = await client.PostAsJsonAsync("/deletion/intake", WithEmailCode(codes.Last.Code));

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Immediate_RightEmailCode_IsNoContent()
    {
        var codes = new CapturingCodeMailer();
        using var host = Host(codes: codes);
        var userId = await SeedCodeOnlyEmailAsync(host);
        var client = Authed(host, userId);
        await client.PostAsync("/account/deletion/reauth-code", content: null);

        var response = await client.PostAsJsonAsync("/deletion/immediate", WithEmailCode(codes.Last.Code));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    // ── Configured grace period ───────────────────────────────────────────

    [Fact]
    public async Task Intake_StagingFiveMinuteGrace_GraceUntilIsFiveMinutesAway()
    {
        using var host = Host(gracePeriod: "00:05:00");
        var userId = await SeedAsync(host, withPassword: false);
        var before = DateTime.UtcNow;

        var response = await Authed(host, userId).PostAsync("/deletion/intake", content: null);

        var graceUntil = (await DataAsync(response)).GetProperty("grace_until").GetDateTime().ToUniversalTime();
        graceUntil.Should().BeCloseTo(before.AddMinutes(5), TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task ConfirmPage_StatesTheConfiguredGracePeriod()
    {
        using var host = Host(gracePeriod: "00:05:00");

        var html = await host.CreateClient().GetStringAsync("/deletion/confirm?token=abc");

        html.Should().Contain("You then have 5 minutes to cancel").And.NotContain("7 days");
    }

    [Fact]
    public async Task Intake_DeviceOnlyAccount_NeedsNoReauth()
    {
        using var host = Host();
        var userId = await SeedAsync(host, withPassword: false);

        var response = await Authed(host, userId).PostAsync("/deletion/intake", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Intake_SixthFailedReauth_IsRateLimited()
    {
        using var host = Host();
        var userId = await SeedAsync(host, withPassword: true);
        var client = Authed(host, userId);
        for (var i = 0; i < 5; i++) await client.PostAsJsonAsync("/deletion/intake", WithPassword("wrong"));

        var response = await client.PostAsJsonAsync("/deletion/intake", WithPassword(Password));

        (response.StatusCode, response.Headers.Contains("Retry-After")).Should().Be((HttpStatusCode.TooManyRequests, true));
    }

    [Fact]
    public async Task Immediate_PasswordAccountWithoutReauth_IsReauthRequired()
    {
        using var host = Host();
        var userId = await SeedAsync(host, withPassword: true);

        var response = await Authed(host, userId).PostAsync("/deletion/immediate", content: null);

        (response.StatusCode, await ErrorCodeAsync(response)).Should().Be((HttpStatusCode.Forbidden, "ReauthRequired"));
    }

    [Fact]
    public async Task Immediate_RightPassword_IsNoContent()
    {
        using var host = Host();
        var userId = await SeedAsync(host, withPassword: true);

        var response = await Authed(host, userId).PostAsJsonAsync("/deletion/immediate", WithPassword(Password));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    // ── Status / resend / cancel-pending ──────────────────────────────────

    [Fact]
    public async Task Status_WithoutToken_IsUnauthorized()
    {
        (await factory.CreateClient().GetAsync("/account/deletion/status")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Status_NoRequest_IsNoneWithNullFields()
    {
        using var host = Host();
        var userId = await SeedAsync(host, withPassword: false);

        var data = await DataAsync(await Authed(host, userId).GetAsync("/account/deletion/status"));

        (data.GetProperty("state").GetString(), data.GetProperty("email_sent_to").ValueKind,
                data.GetProperty("expires_at").ValueKind, data.GetProperty("grace_until").ValueKind)
            .Should().Be(("none", JsonValueKind.Null, JsonValueKind.Null, JsonValueKind.Null));
    }

    [Fact]
    public async Task Resend_NothingPending_IsNotFound()
    {
        using var host = Host();
        var userId = await SeedAsync(host, withPassword: false);

        var response = await Authed(host, userId).PostAsync("/account/deletion/resend", content: null);

        (response.StatusCode, await ErrorCodeAsync(response)).Should().Be((HttpStatusCode.NotFound, "NoPendingConfirmation"));
    }

    [Fact]
    public async Task EmailFlow_RequestStatusResendCancelPending()
    {
        var mailer = new CapturingMailer();
        using var host = Host(confirmByEmail: true, mailer);
        var userId = await SeedAsync(host, withPassword: true);
        var client = Authed(host, userId);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("ar-EG");

        var intake = await client.PostAsJsonAsync("/deletion/intake", WithPassword(Password));
        var status = await DataAsync(await client.GetAsync("/account/deletion/status"));
        var firstToken = mailer.LastToken;
        var resend = await client.PostAsync("/account/deletion/resend", content: null);
        var oldLink = await client.PostAsync($"/deletion/confirm?token={Uri.EscapeDataString(firstToken)}", content: null);
        var cancelled = await DataAsync(await client.PostAsync("/account/deletion/cancel-pending", content: null));

        (intake.StatusCode, status.GetProperty("state").GetString(), resend.StatusCode, oldLink.StatusCode,
                cancelled.GetProperty("state").GetString(), mailer.Languages.Distinct().Single())
            .Should().Be((HttpStatusCode.OK, "awaiting_email_confirmation", HttpStatusCode.OK, HttpStatusCode.Gone, "none", "ar"));
        status.GetProperty("email_sent_to").GetString().Should().MatchRegex(@"^.\*\*\*@.\*\*\*\..+$");
    }

    [Fact]
    public async Task EmailFlow_JsonConfirm_SchedulesWithGraceUntil()
    {
        var mailer = new CapturingMailer();
        using var host = Host(confirmByEmail: true, mailer);
        var userId = await SeedAsync(host, withPassword: false);
        await Authed(host, userId).PostAsync("/deletion/intake", content: null);

        var response = await host.CreateClient().PostAsJsonAsync("/deletion/confirm", new { token = mailer.LastToken });

        var data = await DataAsync(response);
        (response.StatusCode, data.GetProperty("state").GetString(), data.GetProperty("grace_until").ValueKind)
            .Should().Be((HttpStatusCode.OK, "scheduled", JsonValueKind.String));
    }

    [Fact]
    public async Task EmailFlow_CancelLink_InvalidatesTheConfirmLink()
    {
        var mailer = new CapturingMailer();
        using var host = Host(confirmByEmail: true, mailer);
        var userId = await SeedAsync(host, withPassword: false);
        await Authed(host, userId).PostAsync("/deletion/intake", content: null);
        var anonymous = host.CreateClient();
        var token = Uri.EscapeDataString(mailer.LastToken);

        var cancel = await anonymous.PostAsync($"/deletion/cancel?token={token}", content: null);
        var confirm = await anonymous.PostAsync($"/deletion/confirm?token={token}", content: null);

        (cancel.StatusCode, (await cancel.Content.ReadAsStringAsync()).Contains("<html"), confirm.StatusCode)
            .Should().Be((HttpStatusCode.OK, true, HttpStatusCode.Gone));
    }

    // ── Anonymous link endpoints ──────────────────────────────────────────

    [Fact]
    public async Task ConfirmJson_UnknownToken_IsGoneWithCode()
    {
        var response = await factory.CreateClient().PostAsJsonAsync("/deletion/confirm", new { token = "unknown" });

        (response.StatusCode, await ErrorCodeAsync(response)).Should().Be((HttpStatusCode.Gone, "LinkInvalid"));
    }

    [Fact]
    public async Task CancelPage_Anonymous_ShowsButtonWithoutCancelling()
    {
        var response = await factory.CreateClient().GetAsync("/deletion/cancel?token=abc");

        var body = await response.Content.ReadAsStringAsync();
        (response.StatusCode, body.Contains("method=\"post\""), body.Contains("cancel?token=abc"))
            .Should().Be((HttpStatusCode.OK, true, true));
    }

    [Fact]
    public async Task CancelByLink_UnknownToken_IsGone()
    {
        using var host = Host();

        var response = await host.CreateClient().PostAsync("/deletion/cancel?token=unknown", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task Cancel_AnonymousWithoutToken_IsUnauthorized()
    {
        using var host = Host();

        var response = await host.CreateClient().PostAsync("/deletion/cancel", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Cancel_SignedInDuringGrace_StillCancels()
    {
        using var host = Host();
        var userId = await SeedAsync(host, withPassword: false);
        var client = Authed(host, userId);
        await client.PostAsync("/deletion/intake", content: null);

        var response = await client.PostAsync("/deletion/cancel", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    public sealed class CapturingCodeMailer : IReauthCodeMailer
    {
        private readonly List<(string Email, string Code, string Language)> _sent = [];
        public (string Email, string Code, string Language) Last { get { lock (_sent) return _sent[^1]; } }

        public Task SendAsync(string email, string code, string? language, CancellationToken ct)
        {
            lock (_sent) _sent.Add((email, code, language ?? string.Empty));
            return Task.CompletedTask;
        }
    }

    public sealed class CapturingMailer : IDeletionConfirmationMailer
    {
        private readonly List<(string Confirm, string Language)> _sent = [];
        public string LastToken => Uri.UnescapeDataString(_sent[^1].Confirm.Split("token=")[1]);
        public IEnumerable<string> Languages => _sent.Select(s => s.Language);

        public Task<bool> SendAsync(Guid userId, string confirmUrl, string cancelUrl, string language, CancellationToken ct)
        {
            lock (_sent) _sent.Add((confirmUrl, language));
            return Task.FromResult(true);
        }
    }
}
