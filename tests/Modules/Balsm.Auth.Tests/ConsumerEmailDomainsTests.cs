using Balsm.Auth.Domain.ValueObjects;
using FluentAssertions;
using Xunit;

namespace Balsm.Auth.Tests;

public sealed class ConsumerEmailDomainsTests
{
    [Theory]
    [InlineData("jane@gmail.com")]
    [InlineData("jane@googlemail.com")]
    [InlineData("jane@icloud.com")]
    [InlineData("jane@me.com")]
    [InlineData("jane@mac.com")]
    [InlineData("jane@outlook.com")]
    [InlineData("jane@hotmail.com")]
    [InlineData("jane@live.com")]
    [InlineData("jane@msn.com")]
    [InlineData("jane@yahoo.com")]
    [InlineData("jane@ymail.com")]
    [InlineData("jane@aol.com")]
    [InlineData("jane@proton.me")]
    [InlineData("jane@protonmail.com")]
    [InlineData("jane@yahoo.co.uk")]
    [InlineData("jane@hotmail.fr")]
    [InlineData("Jane.Doe@OUTLOOK.COM")]
    [InlineData("  jane@iCloud.com ")]
    public void Contains_ListedProvider_IsTrue(string email) =>
        ConsumerEmailDomains.Contains(email).Should().BeTrue();

    [Theory]
    [InlineData("jane@clinic.example")]
    [InlineData("jane@balsm.health")]
    [InlineData("jane@mail.gmail.com")]
    [InlineData("jane@gmail.com.evil.example")]
    [InlineData("jane@notgmail.com")]
    [InlineData("jane@yahoo.co.evil")]
    [InlineData("abc123@privaterelay.appleid.com")]
    [InlineData("no-at-sign")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Contains_AnythingElse_IsFalse(string? email) =>
        ConsumerEmailDomains.Contains(email).Should().BeFalse();

    [Fact]
    public void All_IsLowercaseWholeDomains()
    {
        ConsumerEmailDomains.All.Should().OnlyContain(d => d == d.ToLowerInvariant() && !d.StartsWith('.') && !d.Contains('*'));
    }
}
