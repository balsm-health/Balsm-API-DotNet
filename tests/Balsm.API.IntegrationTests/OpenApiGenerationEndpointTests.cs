using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Balsm.API.IntegrationTests;

/// <summary>
/// The stripped host that scripts/generate-openapi.sh boots to emit the specs.
/// </summary>
[Collection(nameof(OpenApiGenerationWebAppCollection))]
public sealed class OpenApiGenerationEndpointTests(OpenApiGenerationWebAppFactory factory)
{
    [Fact]
    public async Task OpenApiDocument_ServesTheAggregateSpec()
    {
        var response = await factory.CreateClient().GetAsync("/openapi/v1/all.json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/auth/google")]
    [InlineData("/auth/apple")]
    public async Task OpenApiDocument_BreakingOperation_CarriesBalsmBreakingExtension(string path)
    {
        var post = await PostOperationAsync(path);

        post.GetProperty("x-balsm-breaking").GetBoolean().Should().BeTrue();
        post.GetProperty("x-balsm-breaking-since").GetString().Should().Be("2026-12-08");
        post.GetProperty("x-balsm-breaking-note").GetString().Should().Contain("AccountLinkRequired");
    }

    [Theory]
    [InlineData("/auth/social/link/code")]
    [InlineData("/auth/refresh")]
    public async Task OpenApiDocument_OtherOperation_HasNoBreakingExtension(string path)
    {
        var post = await PostOperationAsync(path);

        post.TryGetProperty("x-balsm-breaking", out _).Should().BeFalse();
    }

    private async Task<JsonElement> PostOperationAsync(string path)
    {
        using var json = JsonDocument.Parse(await factory.CreateClient().GetStringAsync("/openapi/v1/all.json"));
        return json.RootElement.GetProperty("paths").GetProperty(path).GetProperty("post").Clone();
    }

    [Fact]
    public void HostedServices_SharedInfrastructureJobsAreNotRegistered()
    {
        var hosted = factory.Services.GetServices<IHostedService>();

        hosted.Select(s => s.GetType().Namespace ?? string.Empty)
            .Should().NotContain(ns => ns.StartsWith("Balsm.Infrastructure."));
    }
}
