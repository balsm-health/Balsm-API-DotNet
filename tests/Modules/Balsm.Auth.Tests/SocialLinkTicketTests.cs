using Balsm.Auth.Domain.Entities;
using FluentAssertions;
using Xunit;

namespace Balsm.Auth.Tests;

public sealed class SocialLinkTicketTests
{
    private static readonly DateTime Now = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Guid UserA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid UserB = Guid.Parse("00000000-0000-0000-0000-00000000000b");

    private static SocialLinkTicket Ticket(string? email = " Jane@Example.TEST ", bool hidden = false) =>
        SocialLinkTicket.Create("hash", "google", "sub-1", email, true, "EG", "Jane", "Doe", [1, 2, 3], hidden, Now);

    [Fact]
    public void Create_NormalizesEmailAndLivesTenMinutes()
    {
        var ticket = Ticket();

        ticket.ProviderEmail.Should().Be("jane@example.test");
        ticket.ExpiresAt.Should().Be(Now.AddMinutes(10));
        ticket.IsLive(Now.AddMinutes(9)).Should().BeTrue();
        ticket.IsLive(Now.AddMinutes(10)).Should().BeFalse();
    }

    [Fact]
    public void Create_BlankEmail_StoresNone()
    {
        Ticket("  ", hidden: true).ProviderEmail.Should().BeNull();
    }

    [Fact]
    public void Create_MissingSubject_Throws()
    {
        var act = () => SocialLinkTicket.Create("hash", "google", " ", null, false, "EG", null, null, null, false, Now);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void NextCodeAt_InsideResendGap_IsGapEnd()
    {
        var ticket = Ticket();
        ticket.NextCodeAt(Now).Should().BeNull();

        ticket.RecordCode("code-hash", "ar", Now);

        ticket.NextCodeAt(Now.AddSeconds(10)).Should().Be(Now.AddSeconds(30));
        ticket.NextCodeAt(Now.AddSeconds(30)).Should().BeNull();
        ticket.CodesSent.Should().Be(1);
        ticket.Language.Should().Be("ar");
    }

    [Fact]
    public void Target_AnotherAccount_DropsTheCodeSentToTheFirst()
    {
        var ticket = Ticket();
        ticket.Target(UserA, "a@example.test");
        ticket.RecordCode("code-hash", null, Now);

        ticket.Target(UserA, "a@example.test");
        ticket.CodeHash.Should().Be("code-hash");

        ticket.Target(UserB, "b@example.test");
        ticket.CodeHash.Should().BeNull();
        ticket.TargetEmail.Should().Be("b@example.test");
    }

    [Fact]
    public void ClearTarget_ForgetsAccountAndCode()
    {
        var ticket = Ticket();
        ticket.Target(UserA, "a@example.test");
        ticket.RecordCode("code-hash", null, Now);

        ticket.ClearTarget();

        ticket.TargetUserId.Should().BeNull();
        ticket.TargetEmail.Should().BeNull();
        ticket.CodeHash.Should().BeNull();
    }

    [Fact]
    public void Consume_EndsTicketAndDropsNameAndAppleToken()
    {
        var ticket = Ticket();

        ticket.Consume(Now.AddMinutes(1));

        ticket.IsLive(Now.AddMinutes(2)).Should().BeFalse();
        ticket.GivenName.Should().BeNull();
        ticket.FamilyName.Should().BeNull();
        ticket.AppleRefreshTokenCiphertext.Should().BeNull();
    }
}
