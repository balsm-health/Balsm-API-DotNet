using Balsm.Infrastructure.Auth;
using FluentAssertions;
using Xunit;

namespace Balsm.Auth.Tests;

public sealed class GoogleTokenPayloadTests
{
    [Theory]
    [InlineData("jane@gmail.com", true, null, true)]
    [InlineData("Jane.Doe@GoogleMail.com", true, null, true)]
    [InlineData("jane@gmail.com", false, null, false)]
    [InlineData("jane@clinic.example", true, "clinic.example", true)]
    [InlineData("jane@clinic.example", true, "CLINIC.example", true)]
    [InlineData("jane@clinic.example", true, "other.example", false)]
    [InlineData("jane@clinic.example", true, null, false)]
    [InlineData("jane@example.test", true, null, false)]
    [InlineData(null, true, null, false)]
    [InlineData("no-at-sign", true, null, false)]
    public void EmailIsGoogleManaged_OnlyForGmailOrTheAccountsOwnWorkspaceDomain(
        string? email, bool verified, string? hostedDomain, bool expected)
    {
        new GoogleTokenPayload("sub", email, verified, HostedDomain: hostedDomain).EmailIsGoogleManaged.Should().Be(expected);
    }
}
