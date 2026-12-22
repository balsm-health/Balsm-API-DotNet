using Balsm.Auth.Domain.ValueObjects;
using FluentAssertions;
using Xunit;

namespace Balsm.Auth.Tests;

public sealed class SocialAutoLinkRuleTests
{
    [Theory]
    [InlineData("jane@outlook.com", true, false, false, true)]   // consumer provider, verified
    [InlineData("Jane@ICLOUD.com", true, false, false, true)]    // uppercase
    [InlineData("jane@clinic.example", true, false, true, true)] // Google-managed (own Workspace)
    [InlineData("jane@clinic.example", true, false, false, false)] // custom domain
    [InlineData("jane@outlook.com", false, false, false, false)] // unverified
    [InlineData("jane@gmail.com", false, false, true, false)]    // unverified, even if Google-managed
    [InlineData("x@privaterelay.appleid.com", true, true, false, false)] // Apple relay
    [InlineData("jane@icloud.com", true, true, false, false)]    // flagged private
    [InlineData(null, true, false, true, false)]                 // no address
    [InlineData(" ", true, false, true, false)]
    public void Allows_FollowsTheRule(string? email, bool verified, bool relay, bool googleManaged, bool expected) =>
        SocialAutoLinkRule.Allows(email, verified, relay, googleManaged).Should().Be(expected);
}
