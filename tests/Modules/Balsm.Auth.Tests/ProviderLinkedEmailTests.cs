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
}
