using Balsm.Account.Domain.Entities;
using Balsm.Account.Infrastructure.Data;
using Balsm.Deletion.Application.Commands;
using Balsm.Deletion.Infrastructure.Data;
using Balsm.Deletion.Infrastructure.Handlers;
using Balsm.Deletion.Infrastructure.Jobs;
using Balsm.Deletion.Infrastructure.Services;
using Balsm.Infrastructure.Configuration;
using Balsm.SharedKernel.Events;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Balsm.Deletion.Tests;

/// The deletion grace period and the purge schedule come from configuration
/// (Deletion:GracePeriod, Deletion:PurgeCron). Unset they keep the production
/// behaviour (7 days, nightly), and a production deployment refuses to boot
/// with a grace period shorter than 7 days.
public sealed class DeletionGracePeriodConfigTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
    private readonly SqliteConnection _accountConn = Open();
    private readonly SqliteConnection _deletionConn = Open();
    private readonly AccountDbContext _accountDb;
    private readonly DeletionDbContext _db;

    public DeletionGracePeriodConfigTests()
    {
        _accountDb = new AccountDbContext(new DbContextOptionsBuilder<AccountDbContext>().UseSqlite(_accountConn).Options,
            Substitute.For<IDomainEventDispatcher>());
        _db = new DeletionDbContext(new DbContextOptionsBuilder<DeletionDbContext>().UseSqlite(_deletionConn).Options,
            Substitute.For<IDomainEventDispatcher>());
        _accountDb.Database.EnsureCreated();
        _db.Database.EnsureCreated();
    }

    private static SqliteConnection Open()
    {
        var c = new SqliteConnection("Data Source=:memory:");
        c.Open();
        return c;
    }

    public void Dispose()
    {
        _accountDb.Dispose();
        _db.Dispose();
        _accountConn.Dispose();
        _deletionConn.Dispose();
    }

    private static IConfiguration Config(params (string Key, string? Value)[] pairs) => new ConfigurationBuilder()
        .AddInMemoryCollection(pairs.ToDictionary(p => p.Key, p => p.Value))
        .Build();

    private async Task<DateTime?> IntakeAsync(IConfiguration config)
    {
        var account = UserAccount.Create("EG", "en");
        _accountDb.UserAccounts.Add(account);
        await _accountDb.SaveChangesAsync();
        var result = await new IntakeDeletionHandler(_db, _accountDb, Substitute.For<IDeletionConfirmationMailer>(),
                config, new FixedTime(Now), NullLogger<IntakeDeletionHandler>.Instance)
            .Handle(new IntakeDeletionCommand(account.Id, null, null), CancellationToken.None);
        return result.GraceUntil;
    }

    [Fact]
    public void Options_Unset_DefaultToSevenDaysAndNightlyPurge()
    {
        var options = DeletionOptions.From(Config());

        options.GracePeriod.Should().Be(TimeSpan.FromDays(7));
        options.PurgeCron.Should().Be("0 4 * * *");
    }

    [Fact]
    public void Options_Configured_AreRead()
    {
        var options = DeletionOptions.From(Config(("Deletion:GracePeriod", "00:05:00"), ("Deletion:PurgeCron", "* * * * *")));

        options.GracePeriod.Should().Be(TimeSpan.FromMinutes(5));
        options.PurgeCron.Should().Be("* * * * *");
    }

    [Fact]
    public void Options_Empty_AreTheDefaults()
    {
        // An empty env var (Deletion__GracePeriod=) must not bind to a zero grace period.
        var options = DeletionOptions.From(Config(("Deletion:GracePeriod", ""), ("Deletion:PurgeCron", " ")));

        (options.GracePeriod, options.PurgeCron).Should().Be((TimeSpan.FromDays(7), "0 4 * * *"));
    }

    [Fact]
    public void Options_GracePeriodNotATimeSpan_FailsNamingTheKey()
    {
        var act = () => DeletionOptions.From(Config(("Deletion:GracePeriod", "5 minutes")));

        act.Should().Throw<InvalidOperationException>().WithMessage("*Deletion:GracePeriod*00:05:00*");
    }

    [Fact]
    public async Task Intake_Unset_GracePeriodIsSevenDays()
    {
        (await IntakeAsync(Config())).Should().Be(Now.UtcDateTime.AddDays(7));
    }

    [Fact]
    public async Task Intake_ConfiguredFiveMinutes_GracePeriodIsFiveMinutes()
    {
        (await IntakeAsync(Config(("Deletion:GracePeriod", "00:05:00")))).Should().Be(Now.UtcDateTime.AddMinutes(5));
    }

    private static ValidateOptionsResult Validate(string environment, string? deployment, string grace, string cron = "0 4 * * *")
    {
        var host = Substitute.For<IHostEnvironment>();
        host.EnvironmentName.Returns(environment);
        var config = Config(("Deployment:Environment", deployment));
        var options = new DeletionOptions { GracePeriod = TimeSpan.Parse(grace, System.Globalization.CultureInfo.InvariantCulture), PurgeCron = cron };
        return new DeletionOptionsValidator(host, config).Validate(null, options);
    }

    [Theory]
    [InlineData("Production", null)]
    [InlineData("Production", "production")]
    [InlineData("Production", "Prod-typo")]
    [InlineData("Testing", null)]
    public void Validate_ProductionShorterThanSevenDays_Fails(string environment, string? deployment)
    {
        var result = Validate(environment, deployment, "00:05:00");

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Deletion:GracePeriod").And.Contain("7.00:00:00");
    }

    [Theory]
    [InlineData("Production", null, "7.00:00:00")]
    [InlineData("Production", "production", "30.00:00:00")]
    [InlineData("Production", "staging", "00:05:00")]
    [InlineData("Production", " Staging ", "00:05:00")]
    [InlineData("Development", null, "00:05:00")]
    public void Validate_AllowedValues_Succeed(string environment, string? deployment, string grace)
    {
        Validate(environment, deployment, grace).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:05:00")]
    public void Validate_NonPositiveGracePeriod_FailsEverywhere(string grace)
    {
        Validate("Development", "staging", grace).FailureMessage.Should().Contain("Deletion:GracePeriod");
    }

    [Fact]
    public void Validate_InvalidCron_Fails()
    {
        Validate("Development", null, "00:05:00", cron: "every minute").FailureMessage.Should().Contain("Deletion:PurgeCron");
    }

    [Fact]
    public async Task Startup_ProductionWithFiveMinuteGrace_RefusesToStart()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Deletion:GracePeriod"] = "00:05:00" });
        builder.Services.AddDeletionOptions(builder.Configuration);
        using var host = builder.Build();

        var act = () => host.StartAsync();

        (await act.Should().ThrowAsync<OptionsValidationException>()).Which.Message
            .Should().Contain("Deletion:GracePeriod");
    }

    [Fact]
    public async Task Startup_StagingWithFiveMinuteGrace_Starts()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Deletion:GracePeriod"] = "00:05:00",
            ["Deployment:Environment"] = "staging",
        });
        builder.Services.AddDeletionOptions(builder.Configuration);
        using var host = builder.Build();

        await host.StartAsync();
        host.Services.GetRequiredService<IOptions<DeletionOptions>>().Value.GracePeriod.Should().Be(TimeSpan.FromMinutes(5));
        await host.StopAsync();
    }

    [Theory]
    [InlineData("* * * * *", 60)]
    [InlineData("0 4 * * *", 24 * 60 * 60)]
    public void PurgeSchedule_NextRunIsWithinTheCronPeriod(string cron, int maxSeconds)
    {
        var delay = DeletionPurgeJob.DelayUntilNextRun(cron, new DateTime(2026, 12, 1, 8, 0, 30, DateTimeKind.Utc));

        delay.Should().BePositive().And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(maxSeconds));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
