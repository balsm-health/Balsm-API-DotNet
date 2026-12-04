using System.Net;
using System.Net.Http.Json;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Infrastructure.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Balsm.API.IntegrationTests;

/// <summary>
/// Forgot-password on an account made by Google sign-up, end to end and with
/// the code the server actually issued (not the dev override): the sign-up
/// gives the account a passwordless email identity under the dotted Gmail
/// spelling, the person asks for a reset code under the undotted spelling,
/// types the code as the email shows it ("123 456"), and the new password
/// then signs in under either spelling.
/// </summary>
public sealed class SocialSignUpPasswordResetTests(LiteWebAppFactory factory)
    : IClassFixture<LiteWebAppFactory>
{
    private const string NewPassword = "a-new-password-1";

    private const string KnownCode = "482913";

    private WebApplicationFactory<Program> Host() =>
        factory.WithWebHostBuilder(b =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["SocialSignIn:Enabled"] = "true",
                ["Google:ClientId"] = "test.apps.googleusercontent.com",
                ["Apple:ClientId"] = "app.balsm.test",
                // No dev override: only the issued code may pass.
                ["Otp:DevCode"] = "",
            };
            foreach (var (key, value) in settings) b.UseSetting(key, value);
            b.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<GoogleOidcValidator>();
                services.AddScoped<GoogleOidcValidator, VerifiedDottedGmailValidator>();
            });
        });

    [Theory]
    [InlineData("as-issued")]
    [InlineData("as-emailed")]
    public async Task GoogleSignUp_ThenResetUnderUndottedSpelling_SetsPasswordForBothSpellings(string form)
    {
        // One mailbox per case: the fixture's database outlives each case.
        var dotted = $"reset.{form}.m.i@gmail.com";
        var undotted = $"reset{form}mi@gmail.com";
        var host = Host();
        var client = host.CreateClient();

        var signUp = await client.PostAsJsonAsync("/auth/google", new
        {
            id_token = dotted,
            device_id = Guid.NewGuid(),
            device_label = "test",
            country_code = "EG",
        });
        signUp.StatusCode.Should().Be(HttpStatusCode.OK);

        // Passwordless email identity: password sign-in has nothing to check yet.
        (await client.PostAsJsonAsync("/auth/password/sign-in", SignInBody(undotted)))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var request = await client.PostAsJsonAsync("/auth/otp/request", new
        {
            email = undotted,
            country_code = "EG",
            purpose = "reset",
            language = "en",
        });
        request.StatusCode.Should().Be(HttpStatusCode.OK);
        var issued = await RekeyIssuedChallengeAsync(host, undotted);

        // The email shows the code split in two ("123 456"); a pasted copy keeps the gap.
        var typed = form == "as-emailed" ? $"{issued[..3]} {issued[3..]}" : issued;
        var reset = await client.PostAsJsonAsync("/auth/password/reset", new Dictionary<string, string>
        {
            ["email"] = undotted,
            ["code"] = typed,
            ["new_password"] = NewPassword,
        });
        reset.StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.PostAsJsonAsync("/auth/password/sign-in", SignInBody(undotted)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/auth/password/sign-in", SignInBody(dotted)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// The issued code is random and never leaves the server; point the
    /// challenge the request just stored at a known code instead, so the reset
    /// still goes through the real lookup, try counter and hash comparison
    /// (the dev override is off).
    private static async Task<string> RekeyIssuedChallengeAsync(WebApplicationFactory<Program> host, string email)
    {
        using var scope = host.Services.CreateScope();
        var hash = scope.ServiceProvider.GetRequiredService<OtpService>().HashToken(KnownCode);
        var db = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
        var updated = await db.OtpChallenges
            .Where(c => c.EmailNormalized == email && c.ConsumedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.CodeHash, hash));
        updated.Should().Be(1, "the reset request stores exactly one live challenge");
        return KnownCode;
    }

    private static Dictionary<string, object> SignInBody(string email) => new()
    {
        ["email"] = email,
        ["password"] = NewPassword,
        ["device_id"] = TestAuth.DeviceId,
        ["device_label"] = "Test device",
    };

    /// The ID token is the address Google vouches for (the dotted spelling, as
    /// on the real phone); the subject derives from it.
    private sealed class VerifiedDottedGmailValidator(IConfiguration configuration, ILogger<GoogleOidcValidator> logger)
        : GoogleOidcValidator(configuration, logger)
    {
        public override Task<GoogleTokenPayload?> ValidateAsync(string idToken, CancellationToken ct) =>
            Task.FromResult<GoogleTokenPayload?>(new GoogleTokenPayload($"sub-{idToken}", idToken, true, "Given", "Family"));
    }
}
