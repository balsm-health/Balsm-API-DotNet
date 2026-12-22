using System.Net;
using System.Text.Json;
using Balsm.Auth.Api.Controllers;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Balsm.API.IntegrationTests;

/// <summary>
/// <c>GET /auth/providers</c> tells the app which of Apple/Google sign-in to
/// offer: a provider is on only while <c>SocialSignIn:Enabled</c> is true and its
/// client id is set. It is anonymous, never gated, and exposes nothing else.
/// </summary>
public sealed class AuthProvidersEndpointTests(LiteWebAppFactory factory)
    : IClassFixture<LiteWebAppFactory>
{
    private WebApplicationFactory<Program> Host(bool enabled, string google, string apple) =>
        factory.WithWebHostBuilder(b =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["SocialSignIn:Enabled"] = enabled ? "true" : "false",
                ["Google:ClientId"] = google,
                ["Apple:ClientId"] = apple,
            };
            foreach (var (key, value) in settings) b.UseSetting(key, value);
            b.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
        });

    private static async Task<(bool Apple, bool Google, string Raw)> Read(HttpResponseMessage res)
    {
        var raw = await res.Content.ReadAsStringAsync();
        var data = JsonDocument.Parse(raw).RootElement.GetProperty("data");
        return (data.GetProperty("apple").GetBoolean(), data.GetProperty("google").GetBoolean(), raw);
    }

    [Fact]
    public async Task Enabled_and_configured_offers_both_anonymously_with_cache_header()
    {
        using var client = Host(true, "g.apps.googleusercontent.com", "app.balsm.test").CreateClient();

        var res = await client.GetAsync("/auth/providers");

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        res.Headers.CacheControl!.Public.Should().BeTrue();
        res.Headers.CacheControl.MaxAge.Should().Be(TimeSpan.FromSeconds(300));
        var (apple, google, raw) = await Read(res);
        apple.Should().BeTrue();
        google.Should().BeTrue();
        raw.Should().NotContain("googleusercontent").And.NotContain("app.balsm.test");
        JsonDocument.Parse(raw).RootElement.GetProperty("data").EnumerateObject().Should().HaveCount(2);
    }

    [Fact]
    public async Task Disabled_answers_false_false_not_404_and_still_cacheable()
    {
        using var client = Host(false, "g.apps.googleusercontent.com", "app.balsm.test").CreateClient();

        var res = await client.GetAsync("/auth/providers");

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var (apple, google, _) = await Read(res);
        apple.Should().BeFalse();
        google.Should().BeFalse();
        res.Headers.CacheControl!.MaxAge.Should().Be(TimeSpan.FromSeconds(300));
    }

    // The boot check refuses to start with the feature on and an id missing, so
    // the per-provider rule is exercised on the controller directly.
    [Theory]
    [InlineData("", "app.balsm.test", true, false)]
    [InlineData("g.apps.googleusercontent.com", "", false, true)]
    [InlineData("  ", "  ", false, false)]
    [InlineData(null, null, false, false)]
    public void Missing_client_id_turns_only_that_provider_off(
        string? google, string? apple, bool expectApple, bool expectGoogle)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SocialSignIn:Enabled"] = "true",
            ["Google:ClientId"] = google,
            ["Apple:ClientId"] = apple,
        }).Build();
        var controller = new AuthController(null!, config)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        var json = JsonSerializer.Serialize(((OkObjectResult)controller.Providers()).Value);
        var data = JsonDocument.Parse(json).RootElement.GetProperty("data");

        data.GetProperty("apple").GetBoolean().Should().Be(expectApple);
        data.GetProperty("google").GetBoolean().Should().Be(expectGoogle);
    }
}
