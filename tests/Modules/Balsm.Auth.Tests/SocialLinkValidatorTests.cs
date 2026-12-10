using Balsm.Auth.Application.Commands;
using Balsm.Auth.Application.Validators;
using FluentAssertions;
using Xunit;

namespace Balsm.Auth.Tests;

public sealed class SocialLinkValidatorTests
{
    private const string Ticket = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private static readonly Guid DeviceId = Guid.Parse("00000000-0000-0000-0000-0000000000d1");

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", "en")]
    [InlineData(" jane.doe@example.test ", "ar-EG")]
    public void SendCodeValidator_ValidCommand_Passes(string? email, string? language)
    {
        var result = new SendSocialLinkCodeCommandValidator().Validate(new SendSocialLinkCodeCommand(Ticket, email, language));

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void SendCodeValidator_EverythingWrong_ReportsEveryFieldAtOnce()
    {
        var result = new SendSocialLinkCodeCommandValidator().Validate(
            new SendSocialLinkCodeCommand("", "not-an-address", new string('x', 65)));

        result.Errors.Select(e => (e.PropertyName, e.ErrorCode)).Should().BeEquivalentTo(new[]
        {
            ("Ticket", "InvalidTicket"),
            ("Email", "InvalidEmail"),
            ("Language", "InvalidLanguage"),
        });
    }

    [Fact]
    public void SendCodeValidator_OverlongTicketOrEmail_Fails()
    {
        var result = new SendSocialLinkCodeCommandValidator().Validate(
            new SendSocialLinkCodeCommand(new string('t', 129), new string('a', 250) + "@x.test", null));

        result.Errors.Select(e => e.ErrorCode).Should().BeEquivalentTo(["InvalidTicket", "InvalidEmail"]);
    }

    [Theory]
    [InlineData("482913")]
    [InlineData("482 913")]
    [InlineData("482-913")]
    [InlineData("٤٨٢٩١٣")]
    public void VerifyValidator_CodeAsTypedOrPasted_Passes(string code)
    {
        var result = new VerifySocialLinkCommandValidator().Validate(
            new VerifySocialLinkCommand(Ticket, code, DeviceId, "Pixel 9", "Africa/Cairo"));

        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("48291")]
    [InlineData("4829134")]
    [InlineData("48291a")]
    public void VerifyValidator_NotSixDigits_FailsWithInvalidCodeFormat(string code)
    {
        var result = new VerifySocialLinkCommandValidator().Validate(
            new VerifySocialLinkCommand(Ticket, code, DeviceId, "Pixel 9"));

        result.Errors.Should().ContainSingle().Which.ErrorCode.Should().Be("InvalidCodeFormat");
    }

    [Fact]
    public void VerifyValidator_EverythingWrong_ReportsEveryFieldAtOnce()
    {
        var result = new VerifySocialLinkCommandValidator().Validate(
            new VerifySocialLinkCommand(" ", "12", Guid.Empty, new string('d', 129), new string('z', 65)));

        result.Errors.Select(e => (e.PropertyName, e.ErrorCode)).Should().BeEquivalentTo(new[]
        {
            ("Ticket", "InvalidTicket"),
            ("Code", "InvalidCodeFormat"),
            ("DeviceId", "DeviceIdRequired"),
            ("DeviceLabel", "InvalidDeviceLabel"),
            ("TimeZone", "InvalidTimeZone"),
        });
    }

    [Fact]
    public void SeparateValidator_ValidCommand_Passes()
    {
        var result = new CreateSeparateSocialAccountCommandValidator().Validate(
            new CreateSeparateSocialAccountCommand(Ticket, DeviceId, "Pixel 9"));

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void SeparateValidator_EverythingWrong_ReportsEveryFieldAtOnce()
    {
        var result = new CreateSeparateSocialAccountCommandValidator().Validate(
            new CreateSeparateSocialAccountCommand("", Guid.Empty, new string('d', 129)));

        result.Errors.Select(e => (e.PropertyName, e.ErrorCode)).Should().BeEquivalentTo(new[]
        {
            ("Ticket", "InvalidTicket"),
            ("DeviceId", "DeviceIdRequired"),
            ("DeviceLabel", "InvalidDeviceLabel"),
        });
    }
}
