using Google.Apis.Auth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Balsm.Infrastructure.Auth;

// Not sealed: ValidateAsync is virtual so handler tests can stand in for the
// provider without a real signed token.
public class GoogleOidcValidator(IConfiguration configuration, ILogger<GoogleOidcValidator> logger)
{
    // May be missing while SocialSignIn:Enabled is false (the boot check
    // requires it only when enabled); callers check IsConfigured.
    private readonly string? _clientId = configuration["Google:ClientId"];

    /// <summary>False when <c>Google:ClientId</c> is not set: no token can be validated.</summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(_clientId);

    public virtual async Task<GoogleTokenPayload?> ValidateAsync(string idToken, CancellationToken ct)
    {
        if (!IsConfigured) return null;
        try
        {
            var settings = new GoogleJsonWebSignature.ValidationSettings
            {
                Audience = [_clientId!]
            };
            var payload = await GoogleJsonWebSignature.ValidateAsync(idToken, settings);
            return new GoogleTokenPayload(
                payload.Subject,
                payload.Email?.ToLowerInvariant(),
                payload.EmailVerified,
                payload.GivenName,
                payload.FamilyName,
                payload.HostedDomain);
        }
        catch (InvalidJwtException ex)
        {
            logger.LogWarning(ex, "Google ID token validation failed");
            return null;
        }
    }
}

/// <param name="GivenName">The token's <c>given_name</c> claim, when Google sent one.</param>
/// <param name="FamilyName">The token's <c>family_name</c> claim, when Google sent one.</param>
/// <param name="HostedDomain">The token's <c>hd</c> claim: the Google Workspace domain that
/// owns the account, absent for consumer accounts.</param>
public sealed record GoogleTokenPayload(
    string Subject, string? Email, bool EmailVerified, string? GivenName = null, string? FamilyName = null,
    string? HostedDomain = null)
{
    /// <summary>
    /// True when Google itself runs the mailbox: a verified <c>@gmail.com</c> /
    /// <c>@googlemail.com</c> address, or a Workspace account whose <c>hd</c> is the
    /// address's domain. Google's word on such an address is the mailbox owner's,
    /// now; for any other address <c>email_verified</c> only says a code reached it
    /// once, possibly before the address changed hands.
    /// </summary>
    public bool EmailIsGoogleManaged
    {
        get
        {
            if (!EmailVerified || string.IsNullOrWhiteSpace(Email)) return false;
            var at = Email.LastIndexOf('@');
            if (at < 0) return false;
            var domain = Email[(at + 1)..].Trim().ToLowerInvariant();
            return domain is "gmail.com" or "googlemail.com"
                || (!string.IsNullOrWhiteSpace(HostedDomain)
                    && string.Equals(domain, HostedDomain.Trim(), StringComparison.OrdinalIgnoreCase));
        }
    }
}
