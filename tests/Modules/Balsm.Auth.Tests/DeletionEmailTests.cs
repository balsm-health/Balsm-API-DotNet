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
    private static readonly TimeSpan Grace = TimeSpan.FromDays(7);

    [Fact]
    public void Render_English_IsLeftToRightWithBothLinks()
    {
        var message = DeletionEmail.Render("en", Confirm, Cancel, Grace);

        message.Html.Should().Contain("dir=\"ltr\"").And.Contain("lang=\"en\"")
            .And.Contain(Confirm).And.Contain(Cancel);
    }

    [Fact]
    public void Render_Arabic_IsRightToLeftWithArabicSubject()
    {
        var message = DeletionEmail.Render("ar", Confirm, Cancel, Grace);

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
        DeletionEmail.Render(language, Confirm, Cancel, Grace).Html.Should().Contain(text);
    }

    [Fact]
    public void Render_UnknownLanguage_FallsBackToEnglish()
    {
        DeletionEmail.Render("fr", Confirm, Cancel, Grace).Html.Should().Contain("lang=\"en\"");
    }

    [Fact]
    public void Render_EncodesTheLinks()
    {
        DeletionEmail.Render("en", "https://x.test/?a=1&b=<2>", Cancel, Grace).Html
            .Should().Contain("a=1&amp;b=&lt;2&gt;").And.NotContain("<2>");
    }

    [Theory]
    [InlineData("en", 7 * 24 * 60, "you have 7 days to cancel")]
    [InlineData("en", 5, "you have 5 minutes to cancel")]
    [InlineData("ar", 7 * 24 * 60, "لديك 7 أيام للإلغاء")]
    [InlineData("ar", 5, "لديك 5 دقائق للإلغاء")]
    public void Render_StatesTheConfiguredGracePeriod(string language, int minutes, string text)
    {
        DeletionEmail.Render(language, Confirm, Cancel, TimeSpan.FromMinutes(minutes)).Html.Should().Contain(text);
    }

    [Theory]
    [InlineData("en", 1440, "1 day")]
    [InlineData("en", 30 * 1440, "30 days")]
    [InlineData("en", 120, "2 hours")]
    [InlineData("en", 1, "1 minute")]
    [InlineData("en", 90, "90 minutes")]
    [InlineData("ar", 1440, "يوم واحد")]
    [InlineData("ar", 2 * 1440, "يومان")]
    [InlineData("ar", 30 * 1440, "30 يومًا")]
    [InlineData("ar", 1, "دقيقة واحدة")]
    [InlineData("ar", 2, "دقيقتان")]
    [InlineData("ar", 15, "15 دقيقة")]
    [InlineData("ar", 3 * 60, "3 ساعات")]
    public void Duration_IsWrittenInTheLargestWholeUnit(string language, int minutes, string expected)
    {
        DeletionEmail.Duration(TimeSpan.FromMinutes(minutes), language).Should().Be(expected);
    }
}
