using Balsm.Infrastructure.Configuration;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Hosting.Internal;
using Xunit;

namespace Balsm.API.Tests.Configuration;

public class PerBoxSettingsExtensionsTests
{
    private static string[] JsonFilesAddedFor(string environmentName)
    {
        var builder = new ConfigurationBuilder();
        builder.AddPerBoxSettings(new HostingEnvironment { EnvironmentName = environmentName });
        return builder.Sources.OfType<JsonConfigurationSource>().Select(s => s.Path!).ToArray();
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Staging")]
    [InlineData("Production")]
    public void AddPerBoxSettings_DeployedEnvironment_AddsBuildThenLocal(string name)
    {
        JsonFilesAddedFor(name).Should().Equal("appsettings.Build.json", "appsettings.Local.json");
    }

    [Fact]
    public void AddPerBoxSettings_Testing_AddsNothing()
    {
        JsonFilesAddedFor("Testing").Should().BeEmpty();
    }
}
