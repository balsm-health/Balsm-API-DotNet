using Balsm.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Balsm.API.Tests;

/// <summary>
/// With <c>Deletion:ConfirmByEmail</c> on, every deletion request waits on an
/// emailed link; without an email sender none would arrive and nobody could
/// delete their account. That must fail at boot, not on a user's tap.
/// </summary>
public sealed class DeletionEmailBootValidationTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value))
            .Build();

    [Fact]
    public void AddSharedInfrastructure_ConfirmByEmailWithoutResendKey_ThrowsNamingKey()
    {
        var config = Config(("Deletion:ConfirmByEmail", "true"), ("Resend:ApiKey", " "));

        var act = () => new ServiceCollection().AddSharedInfrastructure(config);

        act.Should().Throw<InvalidOperationException>().WithMessage("*Resend:ApiKey*Deletion:ConfirmByEmail*");
    }

    [Fact]
    public void AddSharedInfrastructure_ConfirmByEmailWithResendKey_DoesNotThrow()
    {
        var config = Config(("Deletion:ConfirmByEmail", "true"), ("Resend:ApiKey", "re_x"));

        var act = () => new ServiceCollection().AddSharedInfrastructure(config);

        act.Should().NotThrow();
    }

    [Fact]
    public void AddSharedInfrastructure_ConfirmByEmailOffWithoutKey_DoesNotThrow()
    {
        var config = Config(("Deletion:ConfirmByEmail", "false"));

        var act = () => new ServiceCollection().AddSharedInfrastructure(config);

        act.Should().NotThrow();
    }
}
