using Balsm.Supervisor.Services;
using FluentAssertions;
using Xunit;

namespace Balsm.Supervisor.Tests.Services;

public class FirstRunServiceTests
{
    [Theory]
    [InlineData("Cloud", true, true, false)]        // Cloud never opens a browser
    [InlineData("Standalone", true, false, false)]  // option off (Development)
    [InlineData("Standalone", true, true, true)]    // Standalone first run
    [InlineData("Standalone", false, true, false)]  // later run, setup pending
    [InlineData("standalone", true, true, true)]    // case-insensitive
    [InlineData(null, true, true, true)]            // mode defaults to Standalone
    public void ShouldOpenBrowser_Decides(string? mode, bool isFirstRun, bool option, bool expected)
    {
        FirstRunService.ShouldOpenBrowser(mode, isFirstRun, option).Should().Be(expected);
    }
}
