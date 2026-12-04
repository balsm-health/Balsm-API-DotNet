using Balsm.Infrastructure.Auth;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Balsm.Auth.Tests;

/// <summary>
/// An emailed code is accepted however the email's "482 913" was copied or
/// typed, and nothing else about it is loosened.
/// </summary>
public sealed class OtpCodeTests
{
    private static readonly OtpService Otp = new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Otp:HmacSecret"] = "unit-test-secret",
        }).Build(),
        NullLogger<OtpService>.Instance);

    [Theory]
    [InlineData("482913")]
    [InlineData("482 913")]
    [InlineData(" 482 913 ")]
    [InlineData("482 913")]
    [InlineData("482 913")]
    [InlineData("482-913")]
    [InlineData("٤٨٢٩١٣")]
    [InlineData("۴۸۲۹۱۳")]
    public void Verify_AcceptsTheCodeAsEmailedOrTyped(string presented)
    {
        Otp.Verify(presented, Otp.HashToken("482913")).Should().BeTrue();
    }

    [Theory]
    [InlineData("482914")]
    [InlineData("48291")]
    [InlineData("4829133")]
    [InlineData("")]
    public void Verify_RejectsADifferentCode(string presented)
    {
        Otp.Verify(presented, Otp.HashToken("482913")).Should().BeFalse();
    }
}
