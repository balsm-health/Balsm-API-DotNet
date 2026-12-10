using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Balsm.API.IntegrationTests;

/// <summary>A malformed account-link request is a 400 in the controller's
/// <c>{"error":{"code","fields"}}</c> shape and never reaches the ticket.</summary>
public sealed partial class AuthSocialLinkEndpointTests
{
    [Fact]
    public async Task PostLinkCode_EmptyTicketAndBadEmail_Returns400WithEveryField()
    {
        using var host = Host(new CapturingLinkMailer());

        var response = await host.CreateClient().PostAsJsonAsync("/auth/social/link/code", new { ticket = "", email = "nope" });

        await ShouldBeInvalidAsync(response, "InvalidTicket", ("ticket", "InvalidTicket"), ("email", "InvalidEmail"));
    }

    [Fact]
    public async Task PostLinkVerify_FiveDigitCode_Returns400WithoutUsingATry()
    {
        var mailer = new CapturingLinkMailer();
        using var host = Host(mailer);
        var email = $"{Unique("fmt")}@example.test";
        await SeedAccountAsync(host, email);
        var ticket = (await LinkOfferAsync(await GoogleAsync(host, Unique("g"), email))).GetProperty("ticket").GetString()!;
        await CodeAsync(host, ticket);

        var malformed = await VerifyAsync(host, ticket, "12345");

        await ShouldBeInvalidAsync(malformed, "InvalidCodeFormat", ("code", "InvalidCodeFormat"));
        (await VerifyAsync(host, ticket, mailer.Codes[0].Code)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task PostLinkSeparate_EmptyDeviceIdAndLongLabel_Returns400()
    {
        using var host = Host(new CapturingLinkMailer());

        var response = await host.CreateClient().PostAsJsonAsync("/auth/social/link/separate",
            new { ticket = "t", device_id = Guid.Empty, device_label = new string('d', 129) });

        await ShouldBeInvalidAsync(response, "DeviceIdRequired",
            ("device_id", "DeviceIdRequired"), ("device_label", "InvalidDeviceLabel"));
    }

    private static async Task ShouldBeInvalidAsync(
        HttpResponseMessage response, string code, params (string Field, string Code)[] fields)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = json.RootElement.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be(code);
        error.GetProperty("fields").EnumerateArray()
            .Select(f => (f.GetProperty("field").GetString()!, f.GetProperty("code").GetString()!))
            .Should().BeEquivalentTo(fields);
    }
}
