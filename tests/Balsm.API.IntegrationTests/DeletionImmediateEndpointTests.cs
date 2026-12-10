using System.Net;
using System.Net.Http.Headers;
using Balsm.Infrastructure.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Balsm.API.IntegrationTests;

/// <summary>
/// <c>POST /deletion/immediate</c>: offered only when <c>Deletion:AllowImmediate</c>
/// is true (dev/staging). The default — and production — answers 404.
/// </summary>
[Collection(nameof(LiteWebAppCollection))]
public sealed class DeletionImmediateEndpointTests(LiteWebAppFactory factory)
{
    private static HttpClient Authed(WebApplicationFactory<Program> app)
    {
        var client = app.CreateClient();
        using var scope = app.Services.CreateScope();
        var token = scope.ServiceProvider.GetRequiredService<JwtService>()
            .IssueAccessToken(Guid.NewGuid(), "nobody@example.test");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [Fact]
    public async Task Immediate_WithoutToken_IsUnauthorized()
    {
        var response = await factory.CreateClient().PostAsync("/deletion/immediate", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Immediate_FlagOff_IsNotFound()
    {
        var response = await Authed(factory).PostAsync("/deletion/immediate", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Immediate_FlagOn_IsNoContent()
    {
        using var app = factory.WithWebHostBuilder(b => b.UseSetting("Deletion:AllowImmediate", "true"));

        var response = await Authed(app).PostAsync("/deletion/immediate", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }
}

/// <summary><c>/deletion/confirm</c>: the anonymous emailed-link endpoints.</summary>
[Collection(nameof(LiteWebAppCollection))]
public sealed class DeletionConfirmEndpointTests(LiteWebAppFactory factory)
{
    [Fact]
    public async Task ConfirmPage_Anonymous_ShowsButtonWithoutRedeeming()
    {
        var response = await factory.CreateClient().GetAsync("/deletion/confirm?t=abc");

        var body = await response.Content.ReadAsStringAsync();
        (response.StatusCode, body.Contains("method=\"post\"")).Should().Be((HttpStatusCode.OK, true));
    }

    [Fact]
    public async Task Confirm_UnknownToken_IsGone()
    {
        var client = factory.CreateClient();

        var response = await client.PostAsync("/deletion/confirm?t=unknown", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task Confirm_TooManyAttempts_IsRateLimited()
    {
        // Own host, so its rate-limit store does not starve the shared one.
        using var app = factory.WithWebHostBuilder(_ => { });
        var client = app.CreateClient();
        HttpResponseMessage? last = null;

        for (var i = 0; i <= Balsm.Deletion.Api.DeletionConfirmRateLimitAttribute.Limit + 1; i++)
            last = await client.PostAsync("/deletion/confirm?t=x", content: null);

        last!.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }
}
