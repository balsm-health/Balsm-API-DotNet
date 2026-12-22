using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Testcontainers.PostgreSql;
using Xunit;

namespace Balsm.API.IntegrationTests;

/// <summary>
/// Spins up a Postgres container once per test collection. Starts the real ASP.NET host
/// with overridden CloudDatabase connection string.
/// </summary>
public sealed class TestWebAppFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithImage("postgres:16-alpine")
        .WithDatabase("balsm_test")
        .WithUsername("balsm")
        .WithPassword("balsm_test_pw")
        .Build();

    private readonly string _localDb = Path.Combine(Path.GetTempPath(), $"balsm-pg-local-{Guid.NewGuid():N}.db");

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        TestIsolationGuard.Assert(host.Services.GetRequiredService<IConfiguration>());
        return host;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // UseSetting, not ConfigureAppConfiguration: with top-level Program the
        // app reads builder.Configuration while the WebApplicationBuilder is
        // being built, which is BEFORE ConfigureAppConfiguration callbacks are
        // applied. Configured that way Jwt:Secret arrives empty and the bearer
        // handler throws IDX10703 on the first request, anonymous ones included.
        foreach (var (key, value) in new Dictionary<string, string>
        {
            ["Database:Provider"] = "Sqlite",
            ["Database:ConnectionString"] = $"Data Source={_localDb}",
            ["CloudDatabase:Provider"] = "postgresql",
            ["CloudDatabase:ConnectionString"] = _postgres.GetConnectionString(),
            ["Jwt:Secret"] = "test-secret-at-least-32-bytes-long!!",
            ["Jwt:Issuer"] = "balsm-test",
            ["Jwt:Audience"] = "balsm-app",
            ["Otp:HmacSecret"] = "test-otp-hmac-secret",
            ["DobEncryption:Key"] = Convert.ToBase64String(new byte[32]),
            ["Recovery:Secret"] = "test-recovery-secret",
            // Disable Resend, reCAPTCHA, Sentry in tests
            ["Resend:ApiKey"] = "",
            ["Sentry:Dsn"] = "",
            ["Redis:ConnectionString"] = "",
            // ~19k rows, imported on every boot unless switched off.
            ["CareDirectory:ImportOnStartup"] = "false",
        })
        {
            builder.UseSetting(key, value);
        }

        builder.UseEnvironment("Testing");
    }

    public new async Task DisposeAsync()
    {
        await _postgres.DisposeAsync();
        try
        {
            if (File.Exists(_localDb)) File.Delete(_localDb);
        }
        catch (IOException)
        {
            // A still-open connection holding the file is not a test failure.
        }
    }
}
