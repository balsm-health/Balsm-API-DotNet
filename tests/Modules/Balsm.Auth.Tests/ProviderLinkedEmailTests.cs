using System.Net;
using Balsm.Infrastructure.Auth;
using FluentAssertions;
using Xunit;

namespace Balsm.Auth.Tests;

/// <summary>
/// The "linked" / "sign-in changed" security notice. These read the real
/// layout files the API ships (<c>Templates/account-notice</c>).
/// </summary>
public sealed class ProviderLinkedEmailTests
{
    private static readonly DateTime At = new(2025, 1, 1, 21, 5, 0, DateTimeKind.Utc);

    private static string Layout(string lang) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Templates", "account-notice", $"{lang}.html"));

    [Theory]
    [InlineData("en", false, "Google was linked to your account")]
    [InlineData("en", true, "Your Google sign-in changed")]
    [InlineData("ar", false, "تم ربط Google بحسابك")]
    [InlineData("ar", true, "تغيّر حساب Google لتسجيل الدخول")]
    public void Render_FillsEveryPlaceholder(string lang, bool replaced, string subject)
    {
        var message = ProviderLinkedEmail.Render(Layout(lang), lang, "google", "Pixel 8", At, replaced);

        message.Subject.Should().Be(subject);
        message.Html.Should().NotContain("{{", "every placeholder must be filled");
        message.Html.Should().Contain("Pixel 8");
        message.Html.Should().Contain("cid:balsm-logo");
        message.Html.Should().NotContain("href=\"balsm:", "undoing happens in the app, signed in");
    }

    [Fact]
    public void Render_English_ShowsUtcTimeAndHowToUndo()
    {
        var message = ProviderLinkedEmail.Render(Layout("en"), "en", "apple", "iPhone 15", At, replaced: false);

        message.Subject.Should().Be("Apple was linked to your account");
        WebUtility.HtmlDecode(message.Html).Should().Contain("01/01/2025 · 9:05 PM UTC");
        message.Html.Should().Contain("Profile › Account details › Connected accounts");
        message.Html.Should().Contain("then change your Apple password.");
        message.Html.Should().Contain("This email never contains health information.");
    }

    [Fact]
    public void Render_Arabic_UsesArabicDigits()
    {
        var message = ProviderLinkedEmail.Render(Layout("ar"), "ar-EG", "google", null, At, replaced: false);

        WebUtility.HtmlDecode(message.Html).Should().Contain("٠١/٠١/٢٠٢٥ · ٩:٠٥ م بتوقيت UTC");
    }

    [Fact]
    public void Render_NoDevice_LeavesTheRowOut()
    {
        var withDevice = ProviderLinkedEmail.Render(Layout("en"), "en", "google", "Pixel 8", At, false).Html;
        var without = ProviderLinkedEmail.Render(Layout("en"), "en", "google", "  ", At, false).Html;

        withDevice.Should().Contain(">Device<");
        without.Should().NotContain(">Device<");
    }

    [Fact]
    public void Render_DeviceIsEncodedAndCapped()
    {
        var label = "<script>" + new string('x', 100);

        var html = ProviderLinkedEmail.Render(Layout("en"), "en", "google", label, At, false).Html;

        html.Should().NotContain("<script>");
        html.Should().Contain("&lt;script&gt;" + new string('x', 52) + "<");
    }

    [Fact]
    public void Render_WithoutLayout_SendsThePlainFallback()
    {
        var message = ProviderLinkedEmail.Render(null, "en", "google", "Pixel 8", At, replaced: true);

        message.Subject.Should().Be("Your Google sign-in changed");
        message.Html.Should().Contain("The previous one no longer works.");
    }

    [Fact]
    public void Render_WithTimeZone_ShowsLocalTimeWithoutUtcLabel()
    {
        var html = WebUtility.HtmlDecode(
            ProviderLinkedEmail.Render(Layout("en"), "en", "google", "Pixel 8", At, false, "Africa/Cairo").Html);

        html.Should().Contain("01/01/2025 · 11:05 PM");
        html.Should().NotContain("11:05 PM UTC");
    }

    [Theory]
    [InlineData("Mars/Olympus_Mons")]
    [InlineData("")]
    [InlineData(null)]
    public void Render_UnknownTimeZone_FallsBackToUtc(string? zone)
    {
        var html = WebUtility.HtmlDecode(
            ProviderLinkedEmail.Render(Layout("en"), "en", "google", null, At, false, zone).Html);

        html.Should().Contain("01/01/2025 · 9:05 PM UTC");
    }
}
