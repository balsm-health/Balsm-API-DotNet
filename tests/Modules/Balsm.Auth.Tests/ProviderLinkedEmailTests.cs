using Balsm.Infrastructure.Auth;
using FluentAssertions;
using Xunit;

namespace Balsm.Auth.Tests;

public sealed class ProviderLinkedEmailTests
{
    [Theory]
    [InlineData("en", "google", "Google was linked to your Balsm account", "dir=\"ltr\"")]
    [InlineData("en", "apple", "Apple was linked to your Balsm account", "dir=\"ltr\"")]
    [InlineData("ar", "google", "تم ربط Google بحسابك في بلسم", "dir=\"rtl\"")]
    [InlineData(null, "apple", "Apple was linked to your Balsm account", "dir=\"ltr\"")]
    public void Render_NamesTheProviderInTheLanguage(string? language, string provider, string subject, string dir)
    {
        var message = ProviderLinkedEmail.Render(language, provider);

        message.Subject.Should().Be(subject);
        message.Html.Should().Contain(dir);
        message.Html.Should().NotContain("{0}");
        message.Html.Should().NotContain("href", "the notice carries no link; undoing happens in the app");
    }

    [Fact]
    public void Render_NamesTheDeviceEncodedAndSaysNoHealthData()
    {
        var message = ProviderLinkedEmail.Render("en", "google", "Pixel <8>");

        message.Html.Should().Contain("with Google on Pixel &lt;8&gt;, so we linked Google");
        message.Html.Should().Contain("This email never contains health information.");
        message.Html.Should().Contain("change your Google password");
    }

    [Fact]
    public void Render_ArabicWithoutDevice_UsesTheShortIntro()
    {
        var message = ProviderLinkedEmail.Render("ar", "apple", "  ");

        message.Html.Should().Contain("سجّل أحدهم الدخول إلى حسابك في بلسم باستخدام Apple، فربطنا Apple بحسابك.");
        message.Html.Should().Contain("لا تحتوي هذه الرسالة على أي بيانات صحية.");
    }
}
