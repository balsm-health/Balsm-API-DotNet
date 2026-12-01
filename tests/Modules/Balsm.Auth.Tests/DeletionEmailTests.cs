using Balsm.Infrastructure.Auth;
using FluentAssertions;
using Xunit;

namespace Balsm.Auth.Tests;

/// The account-deletion confirmation email: English or Arabic (right-to-left),
/// with the confirm link, a "Didn't request this?" cancel link and advice.
public sealed class DeletionEmailTests
{
    private const string Confirm = "https://api.example.test/deletion/confirm?token=abc";
    private const string Cancel = "https://api.example.test/deletion/cancel?token=abc";

    [Fact]
    public void Render_English_IsLeftToRightWithBothLinks()
    {
        var message = DeletionEmail.Render("en", Confirm, Cancel);

        message.Html.Should().Contain("dir=\"ltr\"").And.Contain("lang=\"en\"")
            .And.Contain(Confirm).And.Contain(Cancel);
    }

    [Fact]
    public void Render_Arabic_IsRightToLeftWithArabicSubject()
    {
        var message = DeletionEmail.Render("ar", Confirm, Cancel);

        (message.Html.Contains("dir=\"rtl\""), message.Html.Contains("lang=\"ar\""), message.Subject.Any(c => c is >= '؀' and <= 'ۿ'))
            .Should().Be((true, true, true));
    }

    [Theory]
    [InlineData("en", "Didn't request this?")]
    [InlineData("en", "expires in 24 hours")]
    [InlineData("en", "change your password")]
    [InlineData("ar", "لم تطلب هذا؟")]
    [InlineData("ar", "24 ساعة")]
    [InlineData("ar", "كلمة المرور")]
    public void Render_CarriesTheDidNotRequestAdvice(string language, string text)
    {
        DeletionEmail.Render(language, Confirm, Cancel).Html.Should().Contain(text);
    }

    [Fact]
    public void Render_UnknownLanguage_FallsBackToEnglish()
    {
        DeletionEmail.Render("fr", Confirm, Cancel).Html.Should().Contain("lang=\"en\"");
    }

    [Fact]
    public void Render_EncodesTheLinks()
    {
        DeletionEmail.Render("en", "https://x.test/?a=1&b=<2>", Cancel).Html
            .Should().Contain("a=1&amp;b=&lt;2&gt;").And.NotContain("<2>");
    }
}
