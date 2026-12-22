using Microsoft.Extensions.Configuration;

namespace Balsm.Infrastructure.Configuration;

/// <summary>
/// Default HTTP ports when <c>Server:Urls</c> is not set. Cloud mode, the one
/// the apps talk to during development, keeps the familiar 5050; Standalone
/// (the on-prem install) uses 5060, with its admin HTTPS on 5061 (HTTP+1), so
/// both can run on one machine. Deployed Cloud sets <c>Server__Urls</c>
/// explicitly (docker-compose), so these defaults only apply to local runs and
/// Standalone installs.
/// </summary>
public static class ServerPorts
{
    public const int Cloud = 5050;
    public const int Standalone = 5060;
    public const int StandaloneHttps = Standalone + 1;

    /// <c>Server:Urls</c> when configured, else every interface on the mode's default port.
    public static string ResolveUrls(IConfiguration configuration, bool isStandalone)
    {
        var configured = configuration["Server:Urls"];
        if (!string.IsNullOrEmpty(configured)) return configured;
        return $"http://0.0.0.0:{(isStandalone ? Standalone : Cloud)}";
    }
}
