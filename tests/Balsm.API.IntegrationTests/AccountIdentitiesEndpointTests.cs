using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Infrastructure.Auth;
using Balsm.Infrastructure.Encryption;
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
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Balsm.API.IntegrationTests;

/// <summary>
/// <c>/account/identities</c>: the signed-in user connects and disconnects
/// Apple/Google. Linking creates no account, so it works with
/// <c>SocialSignIn:Enabled</c> off; an unconfigured provider is a 404.
/// </summary>
public sealed class AccountIdentitiesEndpointTests(LiteWebAppFactory factory)
    : IClassFixture<LiteWebAppFactory>
{
    private const string RawNonce = "link-nonce";
    private const string InvalidToken = "invalid";

    private WebApplicationFactory<Program> Host(bool clientIdsConfigured = true, RecordingAppleTokenClient? apple = null) =>
        factory.WithWebHostBuilder(b =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["SocialSignIn:Enabled"] = "false",
                ["Google:ClientId"] = clientIdsConfigured ? "test.apps.googleusercontent.com" : "",
                ["Apple:ClientId"] = clientIdsConfigured ? "app.balsm.test" : "",
            };
            foreach (var (key, value) in settings) b.UseSetting(key, value);
            b.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<GoogleOidcValidator>();
                services.AddScoped<GoogleOidcValidator, SubjectIsTokenGoogleValidator>();
                services.RemoveAll<AppleOidcValidator>();
                services.AddScoped<AppleOidcValidator, SubjectIsTokenAppleValidator>();
                if (apple is not null)
                {
                    services.RemoveAll<AppleTokenClient>();
                    services.AddSingleton<AppleTokenClient>(apple);
                }
            });
        });

    private static HttpClient ClientFor(WebApplicationFactory<Program> host, Guid userId)
    {
        var client = host.CreateClient();
        using var scope = host.Services.CreateScope();
        var token = scope.ServiceProvider.GetRequiredService<JwtService>().IssueAccessToken(userId, "jane@example.test");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task SeedAsync(WebApplicationFactory<Program> host, params UserIdentity[] identities)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
        db.UserIdentities.AddRange(identities);
        await db.SaveChangesAsync();
    }

    private static async Task<UserIdentity?> FindAsync(WebApplicationFactory<Program> host, Guid userId, string provider)
    {
        using var scope = host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AuthDbContext>().UserIdentities.AsNoTracking()
            .SingleOrDefaultAsync(i => i.UserId == userId && i.Provider == provider);
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("error").GetProperty("code").GetString();
    }

    private static async Task<List<(string Provider, bool CanDisconnect)>> IdentitiesAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("data").GetProperty("identities").EnumerateArray()
            .Select(e => (e.GetProperty("provider").GetString()!, e.GetProperty("can_disconnect").GetBoolean()))
            .ToList();
    }

    [Fact]
    public async Task Get_EmailUser_ListsEmailIdentity()
    {
        using var host = Host();
        var userId = Guid.NewGuid();
        await SeedAsync(host, UserIdentity.CreateEmail(userId, $"{userId:N}@example.test"));

        var response = await ClientFor(host, userId).GetAsync("/account/identities");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await IdentitiesAsync(response)).Should().Equal(("email", false));
    }

    [Fact]
    public async Task Get_WithoutToken_Returns401()
    {
        using var host = Host();

        var response = await host.CreateClient().GetAsync("/account/identities");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PostGoogle_NewSub_LinksAndReturnsList()
    {
        using var host = Host();
        var userId = Guid.NewGuid();
        await SeedAsync(host, UserIdentity.CreateEmail(userId, $"{userId:N}@example.test"));

        var response = await ClientFor(host, userId)
            .PostAsJsonAsync("/account/identities/google", new { id_token = $"g-{Guid.NewGuid():N}" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await IdentitiesAsync(response)).Should().Equal(("email", false), ("google", true));
    }

    [Fact]
    public async Task PostGoogle_SubOfAnotherAccount_Returns409IdentityInUse()
    {
        using var host = Host();
        var userId = Guid.NewGuid();
        var sub = $"g-{Guid.NewGuid():N}";
        await SeedAsync(host, UserIdentity.Create(Guid.NewGuid(), "google", sub, null));

        var response = await ClientFor(host, userId).PostAsJsonAsync("/account/identities/google", new { id_token = sub });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(response)).Should().Be("IdentityInUse");
    }

    [Fact]
    public async Task PostGoogle_NotConfigured_Returns404()
    {
        using var host = Host(clientIdsConfigured: false);

        var response = await ClientFor(host, Guid.NewGuid())
            .PostAsJsonAsync("/account/identities/google", new { id_token = "g-x" });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PostGoogle_WithoutToken_Returns401()
    {
        using var host = Host();

        var response = await host.CreateClient().PostAsJsonAsync("/account/identities/google", new { id_token = "g-x" });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PostApple_ValidNonce_LinksAndStoresEncryptedRefreshToken()
    {
        var apple = new RecordingAppleTokenClient { ExchangeResult = "r-1" };
        using var host = Host(apple: apple);
        var userId = Guid.NewGuid();
        await SeedAsync(host, UserIdentity.CreateEmail(userId, $"{userId:N}@example.test"));

        var response = await ClientFor(host, userId).PostAsJsonAsync("/account/identities/apple", new
        {
            id_token = $"a-{Guid.NewGuid():N}",
            authorization_code = "code-1",
            nonce = RawNonce,
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var identity = await FindAsync(host, userId, "apple");
        using var scope = host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<AppleRefreshTokenCipher>()
            .Decrypt(identity!.AppleRefreshTokenCiphertext!).Should().Be("r-1");
    }

    [Fact]
    public async Task PostApple_WrongNonce_Returns422InvalidProviderToken()
    {
        using var host = Host();
        var userId = Guid.NewGuid();

        var response = await ClientFor(host, userId).PostAsJsonAsync("/account/identities/apple", new
        {
            id_token = $"a-{Guid.NewGuid():N}",
            authorization_code = "code-1",
            nonce = "not-the-nonce",
        });

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ErrorCodeAsync(response)).Should().Be("InvalidProviderToken");
        (await FindAsync(host, userId, "apple")).Should().BeNull();
    }

    [Fact]
    public async Task DeleteApple_WithEmailLeft_RevokesAndRemoves()
    {
        var apple = new RecordingAppleTokenClient();
        using var host = Host(apple: apple);
        var userId = Guid.NewGuid();
        var identity = UserIdentity.Create(userId, "apple", $"a-{Guid.NewGuid():N}", null);
        using (var scope = host.Services.CreateScope())
            identity.SetAppleRefreshToken(scope.ServiceProvider.GetRequiredService<AppleRefreshTokenCipher>().Encrypt("r-9"));
        await SeedAsync(host, UserIdentity.CreateEmail(userId, $"{userId:N}@example.test"), identity);

        var response = await ClientFor(host, userId).DeleteAsync("/account/identities/apple");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        apple.Revoked.Should().Equal("r-9");
        (await FindAsync(host, userId, "apple")).Should().BeNull();
    }

    [Fact]
    public async Task DeleteGoogle_LastMethod_Returns409LastSignInMethod()
    {
        using var host = Host();
        var userId = Guid.NewGuid();
        await SeedAsync(host, UserIdentity.Create(userId, "google", $"g-{Guid.NewGuid():N}", null));

        var response = await ClientFor(host, userId).DeleteAsync("/account/identities/google");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(response)).Should().Be("LastSignInMethod");
    }

    [Fact]
    public async Task DeleteGoogle_NotLinked_Returns404()
    {
        using var host = Host();
        var userId = Guid.NewGuid();
        await SeedAsync(host, UserIdentity.CreateEmail(userId, $"{userId:N}@example.test"));

        var response = await ClientFor(host, userId).DeleteAsync("/account/identities/google");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PostGoogle_DifferentSubAlreadyLinked_Returns409ProviderAlreadyLinked()
    {
        using var host = Host();
        var userId = Guid.NewGuid();
        await SeedAsync(host, UserIdentity.Create(userId, "google", $"g-{Guid.NewGuid():N}", null));

        var response = await ClientFor(host, userId)
            .PostAsJsonAsync("/account/identities/google", new { id_token = $"g-{Guid.NewGuid():N}" });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(response)).Should().Be("ProviderAlreadyLinked");
    }

    [Fact]
    public async Task PostGoogle_InvalidToken_Returns422InvalidProviderToken()
    {
        using var host = Host();

        var response = await ClientFor(host, Guid.NewGuid())
            .PostAsJsonAsync("/account/identities/google", new { id_token = InvalidToken });

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await ErrorCodeAsync(response)).Should().Be("InvalidProviderToken");
    }

    [Fact]
    public async Task DeleteGoogle_OtherUsersIdentity_IsUntouched()
    {
        using var host = Host();
        var owner = Guid.NewGuid();
        await SeedAsync(host, UserIdentity.CreateEmail(owner, $"{owner:N}@example.test"),
            UserIdentity.Create(owner, "google", $"g-{Guid.NewGuid():N}", null));
        var intruder = Guid.NewGuid();
        await SeedAsync(host, UserIdentity.CreateEmail(intruder, $"{intruder:N}@example.test"));

        var response = await ClientFor(host, intruder).DeleteAsync("/account/identities/google");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await FindAsync(host, owner, "google")).Should().NotBeNull();
    }

    [Fact]
    public async Task PostGoogle_21stCallInWindow_Returns429()
    {
        using var host = Host(clientIdsConfigured: false);
        var client = ClientFor(host, Guid.NewGuid());

        for (var i = 0; i < 20; i++)
            (await client.PostAsJsonAsync("/account/identities/google", new { id_token = "g-x" }))
                .StatusCode.Should().Be(HttpStatusCode.NotFound, $"call {i + 1} is within the limit");
        var limited = await client.PostAsJsonAsync("/account/identities/google", new { id_token = "g-x" });

        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    /// Records Apple calls instead of reaching Apple.
    public sealed class RecordingAppleTokenClient()
        : AppleTokenClient(null!, new ConfigurationBuilder().Build(), NullLogger<AppleTokenClient>.Instance)
    {
        public string? ExchangeResult { get; init; }
        public List<string> Revoked { get; } = [];

        public override bool IsConfigured => true;

        public override Task<string?> ExchangeCodeAsync(string authorizationCode, CancellationToken ct) =>
            Task.FromResult(ExchangeResult);

        public override Task<AppleRevokeOutcome> RevokeAsync(string refreshToken, CancellationToken ct)
        {
            Revoked.Add(refreshToken);
            return Task.FromResult(AppleRevokeOutcome.Revoked);
        }
    }

    /// Treats the ID token as the subject, so tests choose who links.
    private sealed class SubjectIsTokenGoogleValidator(IConfiguration configuration, ILogger<GoogleOidcValidator> logger)
        : GoogleOidcValidator(configuration, logger)
    {
        public override Task<GoogleTokenPayload?> ValidateAsync(string idToken, CancellationToken ct) =>
            Task.FromResult(idToken == InvalidToken ? null : new GoogleTokenPayload(idToken, null, false));
    }

    /// Treats the ID token as the subject and binds it to <see cref="RawNonce"/>.
    private sealed class SubjectIsTokenAppleValidator(
        IConfiguration configuration,
        IHttpClientFactory httpClientFactory,
        HybridCache cache,
        ILogger<AppleOidcValidator> logger)
        : AppleOidcValidator(configuration, httpClientFactory, cache, logger)
    {
        private static readonly string NonceHash =
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(RawNonce))).ToLowerInvariant();

        public override Task<AppleTokenPayload?> ValidateAsync(string idToken, CancellationToken ct) =>
            Task.FromResult<AppleTokenPayload?>(new AppleTokenPayload(idToken, null, false, false, NonceHash));
    }
}
