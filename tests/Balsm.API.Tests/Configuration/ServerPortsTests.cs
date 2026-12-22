using Balsm.Infrastructure.Configuration;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Balsm.API.Tests.Configuration;

public class ServerPortsTests
{
    private static IConfiguration Config(string? urls) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Server:Urls"] = urls })
            .Build();

    [Theory]
    [InlineData(false, "http://0.0.0.0:5050")]
    [InlineData(true, "http://0.0.0.0:5060")]
    public void ResolveUrls_NotConfigured_UsesTheModeDefault(bool isStandalone, string expected)
    {
        ServerPorts.ResolveUrls(Config(null), isStandalone).Should().Be(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolveUrls_Configured_WinsOverTheModeDefault(bool isStandalone)
    {
        ServerPorts.ResolveUrls(Config("http://0.0.0.0:8080"), isStandalone).Should().Be("http://0.0.0.0:8080");
    }

    [Fact]
    public void StandaloneHttps_IsTheHttpPortPlusOne()
    {
        ServerPorts.StandaloneHttps.Should().Be(ServerPorts.Standalone + 1);
    }
}
