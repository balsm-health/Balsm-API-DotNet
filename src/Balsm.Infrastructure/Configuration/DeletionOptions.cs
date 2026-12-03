using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NCrontab;

namespace Balsm.Infrastructure.Configuration;

/// <summary>
/// Account-deletion timing, bound from the <c>Deletion</c> section.
/// Unset, both keep the production behaviour: a 7-day grace period and a
/// nightly purge. Staging and local runs shorten them so a deletion can be
/// tested end to end in minutes.
/// </summary>
public sealed class DeletionOptions
{
    public const string SectionName = "Deletion";
    public const string DefaultPurgeCron = "0 4 * * *"; // 04:00 UTC nightly

    /// <summary>The shortest grace period a production deployment accepts.</summary>
    public static readonly TimeSpan ProductionMinimumGracePeriod = TimeSpan.FromDays(7);

    /// <summary>
    /// <c>Deletion:GracePeriod</c>: how long after a confirmed request the
    /// account can still be cancelled before the purge erases it. A TimeSpan
    /// string, e.g. <c>7.00:00:00</c> or <c>00:05:00</c>.
    /// </summary>
    public TimeSpan GracePeriod { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// <c>Deletion:PurgeCron</c>: UTC cron (5 fields) for the purge job that
    /// erases accounts past their grace period.
    /// </summary>
    public string PurgeCron { get; set; } = DefaultPurgeCron;

    /// <summary>
    /// Reads the section, with the defaults for anything unset or empty (the
    /// binder would read an empty <c>Deletion__GracePeriod=</c> as zero).
    /// </summary>
    public static DeletionOptions From(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var options = new DeletionOptions();

        var grace = section[nameof(GracePeriod)];
        if (!string.IsNullOrWhiteSpace(grace))
        {
            options.GracePeriod = TimeSpan.TryParse(grace.Trim(), CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : throw new InvalidOperationException(
                    $"Deletion:GracePeriod '{grace}' is not a TimeSpan. Use d.hh:mm:ss, e.g. 7.00:00:00 or 00:05:00.");
        }

        var cron = section[nameof(PurgeCron)];
        if (!string.IsNullOrWhiteSpace(cron)) options.PurgeCron = cron.Trim();

        return options;
    }
}

/// <summary>
/// Boot-time check of <see cref="DeletionOptions"/>. The grace period must be
/// positive, the cron must parse, and a production deployment refuses a grace
/// period shorter than 7 days, so a staging value copied into production can
/// never shorten it.
///
/// Production is told apart the way <c>DevOtpCodePolicy</c> does it: from
/// <c>Deployment:Environment</c>, not ASPNETCORE_ENVIRONMENT (docker-compose
/// sets that to Production on the staging box too). Anything but "staging" —
/// unset and misspelt included — counts as production. A Development host (a
/// laptop) is exempt.
/// </summary>
public sealed class DeletionOptionsValidator(IHostEnvironment environment, IConfiguration configuration)
    : IValidateOptions<DeletionOptions>
{
    public ValidateOptionsResult Validate(string? name, DeletionOptions options)
    {
        var failures = new List<string>();

        if (options.GracePeriod <= TimeSpan.Zero)
        {
            failures.Add($"Deletion:GracePeriod must be greater than zero (got {options.GracePeriod}).");
        }
        else if (IsProductionDeployment && options.GracePeriod < DeletionOptions.ProductionMinimumGracePeriod)
        {
            failures.Add(
                $"Deletion:GracePeriod is {options.GracePeriod}, but production requires at least " +
                $"{DeletionOptions.ProductionMinimumGracePeriod:d\\.hh\\:mm\\:ss} (7 days). Unset Deletion__GracePeriod " +
                "(PROD_DELETION_GRACE_PERIOD) or set it to 7.00:00:00 or longer. Shorter values are for " +
                "Deployment__Environment=staging only.");
        }

        if (CrontabSchedule.TryParse(options.PurgeCron) is null)
        {
            failures.Add($"Deletion:PurgeCron '{options.PurgeCron}' is not a valid 5-field cron expression.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private bool IsProductionDeployment =>
        !environment.IsDevelopment()
        && (configuration["Deployment:Environment"] ?? "production").Trim().ToLowerInvariant() != "staging";
}

public static class DeletionOptionsRegistration
{
    /// <summary>Binds <see cref="DeletionOptions"/> and validates it when the host starts.</summary>
    public static IServiceCollection AddDeletionOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<DeletionOptions>()
            .Configure(o =>
            {
                var read = DeletionOptions.From(configuration);
                o.GracePeriod = read.GracePeriod;
                o.PurgeCron = read.PurgeCron;
            })
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<DeletionOptions>, DeletionOptionsValidator>());
        return services;
    }
}
