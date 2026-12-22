using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Infrastructure.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Balsm.API.IntegrationTests;

/// <summary>
/// <c>has_password</c> on each sign-in method of <c>/account/identities</c>: true only
/// for an email identity whose password is set, so the app can offer "Set password".
/// A Google sign-up creates a password-less email identity; <c>POST /auth/password</c>
/// sets it.
/// </summary>
public sealed class AccountIdentitiesHasPasswordTests(LiteWebAppFactory factory)
    : IClassFixture<LiteWebAppFactory>
{
    private WebApplicationFactory<Program> Host() =>
        factory.WithWebHostBuilder(b =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["SocialSignIn:Enabled"] = "true",
                ["Google:ClientId"] = "test.apps.googleusercontent.com",
                ["Apple:ClientId"] = "app.balsm.test",
            };
            foreach (var (key, value) in settings) b.UseSetting(key, value);
            b.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<GoogleOidcValidator>();
                services.AddScoped<GoogleOidcValidator, VerifiedEmailGoogleValidator>();
            });
        });

    private static async Task<(Guid UserId, HttpClient Client)> GoogleSignUpAsync(WebApplicationFactory<Program> host)
    {
        var token = $"g-{Guid.NewGuid():N}";
        var response = await host.CreateClient().PostAsJsonAsync("/auth/google", new
        {
            id_token = token,
            device_id = Guid.NewGuid(),
            device_label = "test",
            country_code = "EG",
        });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = json.RootElement.GetProperty("data");
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", data.GetProperty("access_token").GetString());
        return (data.GetProperty("user_id").GetGuid(), client);
    }

    private static async Task<Dictionary<string, JsonElement>> ListAsync(HttpClient client)
    {
        var response = await client.GetAsync("/account/identities");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("data").GetProperty("identities").EnumerateArray()
            .ToDictionary(e => e.GetProperty("provider").GetString()!, e => e.Clone());
    }

    [Fact]
    public async Task Get_AfterGoogleSignUp_EmailHasNoPassword_GoogleNever()
    {
        using var host = Host();
        var (_, client) = await GoogleSignUpAsync(host);

        var list = await ListAsync(client);

        list["email"].GetProperty("has_password").GetBoolean().Should().BeFalse();
        list["google"].GetProperty("has_password").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Get_AfterSetPassword_EmailHasPassword_GoogleStillNot()
    {
        using var host = Host();
        var (_, client) = await GoogleSignUpAsync(host);

        var set = await client.PostAsJsonAsync("/auth/password", new { password = "correct-horse-battery" });
        set.StatusCode.Should().Be(HttpStatusCode.OK);

        var list = await ListAsync(client);
        list["email"].GetProperty("has_password").GetBoolean().Should().BeTrue();
        list["google"].GetProperty("has_password").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Get_AppleOnlyAccount_HasPasswordFalse()
    {
        using var host = Host();
        var userId = Guid.NewGuid();
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
            db.UserIdentities.Add(UserIdentity.Create(userId, "apple", $"a-{userId:N}", null));
            await db.SaveChangesAsync();
        }
        var client = host.CreateClient();
        using (var scope = host.Services.CreateScope())
        {
            var token = scope.ServiceProvider.GetRequiredService<JwtService>().IssueAccessToken(userId, "jane@example.test");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        var list = await ListAsync(client);

        list["apple"].GetProperty("has_password").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Get_ResponseNeverExposesPasswordHash()
    {
        using var host = Host();
        var (_, client) = await GoogleSignUpAsync(host);
        await client.PostAsJsonAsync("/auth/password", new { password = "correct-horse-battery" });

        var body = await (await client.GetAsync("/account/identities")).Content.ReadAsStringAsync();

        body.Should().NotContainEquivalentOf("hash").And.NotContain("correct-horse-battery");
    }

    private sealed class VerifiedEmailGoogleValidator(IConfiguration configuration, ILogger<GoogleOidcValidator> logger)
        : GoogleOidcValidator(configuration, logger)
    {
        public override Task<GoogleTokenPayload?> ValidateAsync(string idToken, CancellationToken ct) =>
            Task.FromResult<GoogleTokenPayload?>(
                new GoogleTokenPayload(idToken, $"{idToken}@example.test", true, "Given", "Family"));
    }
}
