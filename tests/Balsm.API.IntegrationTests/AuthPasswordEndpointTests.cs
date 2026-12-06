using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Xunit;

namespace Balsm.API.IntegrationTests;

/// <summary>
/// The password routes of <c>AuthController</c> over real HTTP:
/// <c>/auth/password</c> (set), <c>/auth/password/sign-in</c> and
/// <c>/auth/password/reset</c>, with their 400/401/423 mappings.
/// </summary>
[Collection(nameof(AuthWebAppCollection))]
public sealed class AuthPasswordEndpointTests(LiteWebAppFactory factory)
{
    private const string Password = "correct-horse-battery";

    [Fact]
    public async Task SetPassword_WithoutToken_Returns401()
    {
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/auth/password", new Dictionary<string, string> { ["password"] = Password });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task SetPassword_SignedIn_ReturnsPasswordSet()
    {
        var user = await TestAuth.SignInAsync(factory, "set-password@example.test");
        var client = TestAuth.CreateClient(factory, user.AccessToken);

        var response = await client.PostAsJsonAsync("/auth/password", new Dictionary<string, string> { ["password"] = Password });

        (await TestAuth.ReadDataAsync(response)).GetProperty("password_set").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task SetPassword_TooShort_Returns400()
    {
        var user = await TestAuth.SignInAsync(factory, "set-short@example.test");
        var client = TestAuth.CreateClient(factory, user.AccessToken);

        var response = await client.PostAsJsonAsync("/auth/password", new Dictionary<string, string> { ["password"] = "short" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task SetPassword_FirstTime_NeedsNoCurrentPassword_AndKeepsCallersSession()
    {
        var user = await TestAuth.SignInAsync(factory, "set-keep@example.test");
        var client = TestAuth.CreateClient(factory, user.AccessToken);

        var set = await client.PostAsJsonAsync("/auth/password",
            new Dictionary<string, object> { ["password"] = Password, ["device_id"] = user.DeviceId });

        set.StatusCode.Should().Be(HttpStatusCode.OK);
        (await RefreshAsync(user.RefreshToken, user.DeviceId)).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ChangePassword_RevokesOtherSessions_KeepsCurrentOne()
    {
        const string email = "change-sessions@example.test";
        var user = await TestAuth.SignInAsync(factory, email);
        var client = TestAuth.CreateClient(factory, user.AccessToken);
        (await client.PostAsJsonAsync("/auth/password",
            new Dictionary<string, object> { ["password"] = Password, ["device_id"] = user.DeviceId }))
            .EnsureSuccessStatusCode();
        var otherDevice = Guid.NewGuid();
        var other = await factory.CreateClient().PostAsJsonAsync("/auth/password/sign-in", new Dictionary<string, object>
        {
            ["email"] = email,
            ["password"] = Password,
            ["device_id"] = otherDevice,
            ["device_label"] = "Other",
        });
        other.EnsureSuccessStatusCode();
        var otherRefresh = (await TestAuth.ReadDataAsync(other)).GetProperty("refresh_token").GetString()!;
        // The first set kept device A only; sign in again on A to get a live token for it.
        var again = await factory.CreateClient().PostAsJsonAsync("/auth/password/sign-in", new Dictionary<string, object>
        {
            ["email"] = email,
            ["password"] = Password,
            ["device_id"] = user.DeviceId,
            ["device_label"] = "A",
        });
        var current = await TestAuth.ReadDataAsync(again);

        var change = await client.PostAsJsonAsync("/auth/password", new Dictionary<string, object>
        {
            ["password"] = "another-long-password",
            ["current_password"] = Password,
            ["device_id"] = user.DeviceId,
        });

        change.StatusCode.Should().Be(HttpStatusCode.OK);
        (await RefreshAsync(current.GetProperty("refresh_token").GetString()!, user.DeviceId)).Should().Be(HttpStatusCode.OK);
        (await RefreshAsync(otherRefresh, otherDevice)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ChangePassword_MissingCurrentPassword_Returns403CurrentPasswordRequired()
    {
        var user = await TestAuth.SignInAsync(factory, "change-missing@example.test");
        var client = TestAuth.CreateClient(factory, user.AccessToken);
        (await client.PostAsJsonAsync("/auth/password", new Dictionary<string, string> { ["password"] = Password }))
            .EnsureSuccessStatusCode();

        var response = await client.PostAsJsonAsync("/auth/password", new Dictionary<string, string> { ["password"] = "another-long-password" });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await TestAuth.ReadErrorCodeAsync(response)).Should().Be("CurrentPasswordRequired");
    }

    [Fact]
    public async Task ChangePassword_WrongCurrentPassword_Returns403_AndOldPasswordStillWorks()
    {
        const string email = "change-wrong@example.test";
        var user = await TestAuth.SignInAsync(factory, email);
        var client = TestAuth.CreateClient(factory, user.AccessToken);
        (await client.PostAsJsonAsync("/auth/password", new Dictionary<string, string> { ["password"] = Password }))
            .EnsureSuccessStatusCode();

        var response = await client.PostAsJsonAsync("/auth/password", new Dictionary<string, string>
        {
            ["password"] = "another-long-password",
            ["current_password"] = "not-the-password",
        });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await TestAuth.ReadErrorCodeAsync(response)).Should().Be("CurrentPasswordInvalid");
        (await factory.CreateClient().PostAsJsonAsync("/auth/password/sign-in", SignInBody(email, Password)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ChangePassword_FiveWrongCurrentPasswords_Locks423()
    {
        var user = await TestAuth.SignInAsync(factory, "change-lock@example.test");
        var client = TestAuth.CreateClient(factory, user.AccessToken);
        (await client.PostAsJsonAsync("/auth/password", new Dictionary<string, string> { ["password"] = Password }))
            .EnsureSuccessStatusCode();
        var body = new Dictionary<string, string> { ["password"] = "another-long-password", ["current_password"] = "nope-nope-nope" };

        for (var i = 0; i < 5; i++) await client.PostAsJsonAsync("/auth/password", body);
        var locked = await client.PostAsJsonAsync("/auth/password", body);

        locked.StatusCode.Should().Be((HttpStatusCode)423);
        locked.Headers.Contains("Retry-After").Should().BeTrue();
    }

    private async Task<HttpStatusCode> RefreshAsync(string refreshToken, Guid deviceId) =>
        (await factory.CreateClient().PostAsJsonAsync("/auth/refresh",
            new Dictionary<string, object> { ["refresh_token"] = refreshToken, ["device_id"] = deviceId })).StatusCode;

    [Fact]
    public async Task PasswordSignIn_CorrectPassword_ReturnsReturningUserSession()
    {
        const string email = "sign-in-ok@example.test";
        await SignUpWithPasswordAsync(email);
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/auth/password/sign-in", SignInBody(email, Password));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await TestAuth.ReadDataAsync(response)).GetProperty("is_new_user").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task PasswordSignIn_WrongPassword_Returns401InvalidCredentials()
    {
        const string email = "sign-in-wrong@example.test";
        await SignUpWithPasswordAsync(email);
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/auth/password/sign-in", SignInBody(email, "not-the-password"));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await TestAuth.ReadErrorCodeAsync(response)).Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task PasswordSignIn_LockedAddress_Returns423()
    {
        const string email = "sign-in-locked@example.test";
        await TestAuth.LockAsync(factory, email);
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/auth/password/sign-in", SignInBody(email, Password));

        response.StatusCode.Should().Be(HttpStatusCode.Locked);
    }

    [Fact]
    public async Task ResetPassword_ValidCode_ReturnsPasswordReset()
    {
        const string email = "reset-ok@example.test";
        await TestAuth.SignInAsync(factory, email);
        await TestAuth.SeedChallengeAsync(factory, email);
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/auth/password/reset", ResetBody(email, TestAuth.Code));

        (await TestAuth.ReadDataAsync(response)).GetProperty("password_reset").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task ResetPassword_WrongCode_Returns401()
    {
        const string email = "reset-wrong@example.test";
        await TestAuth.SignInAsync(factory, email);
        await TestAuth.SeedChallengeAsync(factory, email);
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/auth/password/reset", ResetBody(email, "000000"));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ResetPassword_LockedAddress_Returns423()
    {
        const string email = "reset-locked@example.test";
        await TestAuth.LockAsync(factory, email);
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/auth/password/reset", ResetBody(email, TestAuth.Code));

        response.StatusCode.Should().Be(HttpStatusCode.Locked);
    }

    private async Task SignUpWithPasswordAsync(string email)
    {
        var user = await TestAuth.SignInAsync(factory, email);
        var set = await TestAuth.CreateClient(factory, user.AccessToken)
            .PostAsJsonAsync("/auth/password", new Dictionary<string, string> { ["password"] = Password });
        set.EnsureSuccessStatusCode();
    }

    private static Dictionary<string, object> SignInBody(string email, string password) => new()
    {
        ["email"] = email,
        ["password"] = password,
        ["device_id"] = TestAuth.DeviceId,
        ["device_label"] = "Test device",
    };

    private static Dictionary<string, string> ResetBody(string email, string code) => new()
    {
        ["email"] = email,
        ["code"] = code,
        ["new_password"] = "a-new-password-1",
    };
}
