using Microsoft.Extensions.Configuration;

namespace Balsm.E2E.Tests;

/// <summary>
/// Fails the host boot if a test host would touch a developer's real databases or Redis.
/// Test hosts must use throwaway SQLite files (or a Testcontainers Postgres on a random port).
/// </summary>
internal static class TestIsolationGuard
{
    private static readonly string[] Keys =
    [
        "Database:ConnectionString",
        "CloudDatabase:ConnectionString",
        "Redis:ConnectionString",
    ];

    public static void Assert(IConfiguration configuration)
    {
        foreach (var key in Keys)
        {
            var value = configuration[key];
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (IsLocalServiceOnWellKnownPort(value))
                throw new InvalidOperationException(
                    $"Test host would use a developer-local service via '{key}' ({value}). " +
                    "Tests must run against an isolated store (SQLite file or Testcontainers).");
        }
    }

    private static bool IsLocalServiceOnWellKnownPort(string connectionString)
    {
        var s = connectionString.ToLowerInvariant();
        var local = s.Contains("host=localhost") || s.Contains("host=127.0.0.1")
            || s.Contains("server=localhost") || s.Contains("server=127.0.0.1")
            || s.StartsWith("localhost") || s.StartsWith("127.0.0.1");
        if (!local) return false;
        // An opt-in throwaway E2E database (BALSM_E2E_POSTGRES) is isolated by name.
        if (s.Contains("database=balsm_e2e")) return false;
        // Postgres 5432/5433 (Npgsql default 5432 when no port), Redis 6379.
        return s.Contains("port=5432") || s.Contains("port=5433") || s.Contains(":6379")
            || s.Contains(":5432") || s.Contains(":5433")
            || !s.Contains("port=");
    }
}
