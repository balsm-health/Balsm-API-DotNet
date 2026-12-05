using Microsoft.Extensions.Configuration;
using Xunit;

namespace Balsm.API.IntegrationTests;

public sealed class TestIsolationGuardTests
{
    private static IConfiguration Config(string key, string value) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();

    [Theory]
    [InlineData("CloudDatabase:ConnectionString", "Host=localhost;Port=5433;Database=balsm_cloud_dev;Username=postgres")]
    [InlineData("Database:ConnectionString", "Host=127.0.0.1;Port=5432;Database=balsm_dev")]
    [InlineData("Database:ConnectionString", "Host=localhost;Database=balsm_dev")]
    [InlineData("Redis:ConnectionString", "localhost:6379")]
    public void Assert_LocalDeveloperService_Throws(string key, string value) =>
        Assert.Throws<InvalidOperationException>(() => TestIsolationGuard.Assert(Config(key, value)));

    [Theory]
    [InlineData("CloudDatabase:ConnectionString", "Host=localhost;Port=49321;Database=balsm_test")]
    [InlineData("Database:ConnectionString", "Data Source=/tmp/x.db")]
    [InlineData("Redis:ConnectionString", "")]
    public void Assert_IsolatedStore_Passes(string key, string value) =>
        TestIsolationGuard.Assert(Config(key, value));
}
