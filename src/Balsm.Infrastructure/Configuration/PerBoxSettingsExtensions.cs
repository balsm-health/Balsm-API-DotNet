using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Balsm.Infrastructure.Configuration;

public static class PerBoxSettingsExtensions
{
    /// Adds the two per-box files, appsettings.Build.json (baked from the repo-root
    /// .env at build) and appsettings.Local.json (per-box overrides), both optional
    /// and gitignored. The "Testing" environment (integration-test hosts) skips
    /// them: a developer's appsettings.Local.json points at their real databases
    /// and, being added after the test host's own settings, would win over them.
    /// Tests must never touch those databases.
    public static IConfigurationBuilder AddPerBoxSettings(this IConfigurationBuilder configuration, IHostEnvironment environment)
    {
        if (environment.IsEnvironment("Testing")) return configuration;
        return configuration
            .AddJsonFile("appsettings.Build.json", optional: true, reloadOnChange: false)
            .AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);
    }
}
