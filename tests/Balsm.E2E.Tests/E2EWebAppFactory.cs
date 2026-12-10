using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Balsm.E2E.Tests;

/// <summary>
/// The whole host — every module, the real middleware pipeline, migrations
/// applied on boot — against throwaway SQLite files, driven over HTTP only.
/// Opt-in PostgreSQL: set <c>BALSM_E2E_POSTGRES</c> to the connection string of a
/// throwaway database whose name starts with <c>balsm_e2e</c>; the cloud
/// contexts use the same server with <c>_cloud</c> appended to the name. Both
/// databases must exist. On empty databases the test classes, booting in
/// parallel, race to apply migrations: run one class first to migrate them.
/// </summary>
public sealed class E2EWebAppFactory : WebApplicationFactory<Program>
{
    private readonly string _localDb = Path.Combine(Path.GetTempPath(), $"balsm-e2e-{Guid.NewGuid():N}.db");
    private readonly string _cloudDb = Path.Combine(Path.GetTempPath(), $"balsm-e2e-cloud-{Guid.NewGuid():N}.db");

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        TestIsolationGuard.Assert(host.Services.GetRequiredService<IConfiguration>());
        return host;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // UseSetting, not ConfigureAppConfiguration: top-level Program reads its
        // configuration before ConfigureAppConfiguration callbacks apply.
        var postgres = Environment.GetEnvironmentVariable("BALSM_E2E_POSTGRES");
        string? cloudPostgres = null;
        if (postgres is not null)
        {
            var cloud = new Npgsql.NpgsqlConnectionStringBuilder(postgres);
            cloud.Database += "_cloud";
            cloudPostgres = cloud.ConnectionString;
        }
        foreach (var (key, value) in new Dictionary<string, string>
        {
            ["Database:Provider"] = postgres is null ? "Sqlite" : "postgresql",
            ["Database:ConnectionString"] = postgres ?? $"Data Source={_localDb}",
            ["CloudDatabase:Provider"] = postgres is null ? "Sqlite" : "postgresql",
            ["CloudDatabase:ConnectionString"] = cloudPostgres ?? $"Data Source={_cloudDb}",
            ["Jwt:Secret"] = "test-secret-at-least-32-bytes-long!!",
            ["Jwt:Issuer"] = "balsm-test",
            ["Jwt:Audience"] = "balsm-app",
            ["Otp:HmacSecret"] = "test-otp-hmac-secret",
            ["DobEncryption:Key"] = Convert.ToBase64String(new byte[32]),
            ["CareTeamEncryption:Key"] = Convert.ToBase64String(new byte[32]),
            ["Recovery:Secret"] = "test-recovery-secret",
            ["Resend:ApiKey"] = "",
            ["Sentry:Dsn"] = "",
            ["Redis:ConnectionString"] = "",
            ["CareDirectory:ImportOnStartup"] = "false",
        })
        {
            builder.UseSetting(key, value);
        }

        builder.UseEnvironment("Testing");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        foreach (var path in new[] { _localDb, _cloudDb })
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (IOException)
            {
                // A still-open connection holding the file is not a test failure.
            }
        }
    }
}
