using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Xunit;

namespace Balsm.API.IntegrationTests;

/// <summary>
/// <c>DeletionController</c> request-then-cancel flow over real HTTP, for an
/// account created by the API's own OTP sign-in.
/// </summary>
[Collection(nameof(LiteWebAppCollection))]
public sealed class DeletionEndpointTests(LiteWebAppFactory factory)
{
    [Fact]
    public async Task Intake_SignedIn_ReturnsAGraceWindowAWeekOut()
    {
        var client = await SignedInClientAsync("deletion-intake@example.test");

        var response = await client.PostAsJsonAsync("/deletion/intake", new
        {
            reason_code = "user_request",
            reauth = new { method = "password", password = Password },
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await TestAuth.ReadDataAsync(response)).GetProperty("grace_until").GetDateTime()
            .Should().BeCloseTo(DateTime.UtcNow.AddDays(7), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task Cancel_PendingDeletion_ReturnsCancelled()
    {
        var client = await SignedInClientAsync("deletion-cancel@example.test");
        await client.PostAsJsonAsync("/deletion/intake", new { reauth = new { method = "password", password = Password } });

        var response = await client.PostAsync("/deletion/cancel", content: null);

        (await TestAuth.ReadDataAsync(response)).GetProperty("cancelled").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Cancel_NothingPending_Returns409CancellationFailed()
    {
        var client = await SignedInClientAsync("deletion-cancel-none@example.test");

        var response = await client.PostAsync("/deletion/cancel", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TestAuth.ReadErrorCodeAsync(response)).Should().Be("CancellationFailed");
    }

    [Fact]
    public async Task Cancel_WithoutToken_Returns401()
    {
        var response = await factory.CreateClient().PostAsync("/deletion/cancel", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // Deletion re-authenticates (#52): the account gets a password so intake
    // can re-enter it.
    private const string Password = "correct horse battery";

    private async Task<HttpClient> SignedInClientAsync(string email)
    {
        var user = await TestAuth.SignInAsync(factory, email);
        var client = TestAuth.CreateClient(factory, user.AccessToken);
        (await client.PostAsJsonAsync("/auth/password", new Dictionary<string, string> { ["password"] = Password }))
            .EnsureSuccessStatusCode();
        return client;
    }
}
