using Balsm.Auth.Application.Commands;
using Balsm.Auth.Domain;
using Balsm.Geofence.Domain;
using Balsm.Infrastructure.Auth;
using Balsm.Infrastructure.OpenApi;
using Balsm.SharedKernel.Results;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using System.ComponentModel;
using System.Security.Claims;
using System.Text.Json;

namespace Balsm.Auth.Api.Controllers;

[ApiController]
[Route("auth")]
public sealed class AuthController(IMediator mediator, IConfiguration configuration) : ControllerBase
{
    /// <summary>
    /// Whether Apple/Google sign-in is offered to new users, so ops can switch it
    /// off without a release. While off, an existing Apple/Google identity still
    /// signs in (switching off must not lock anyone out); a sign-in that would
    /// create an account gets 404 rather than 403: a feature that is not offered
    /// should not announce itself.
    /// </summary>
    private bool SocialSignInEnabled => configuration.GetValue("SocialSignIn:Enabled", false);

    /// <summary>
    /// Whether a first Google/Apple sign-in whose provider-verified address already signs
    /// in to an account is linked to it without a code, when the address is Google-managed
    /// (Google only) or at a consumer mailbox provider (<c>ConsumerEmailDomains</c>) and not
    /// an Apple relay (default true, like Logto's automatic account linking). Off: that
    /// match gets the 409 offer and the emailed code like any other address.
    /// <c>SocialSignIn:AutoLinkVerifiedConsumerEmail</c>; when unset, the older
    /// <c>SocialSignIn:AutoLinkGoogleManaged</c> still decides.
    /// </summary>
    private bool AutoLinkVerifiedConsumerEmail =>
        configuration.GetValue<bool?>("SocialSignIn:AutoLinkVerifiedConsumerEmail")
        ?? configuration.GetValue("SocialSignIn:AutoLinkGoogleManaged", true);

    // POST /auth/otp/request  (T071)
    [HttpPost("otp/request")]
    [AllowAnonymous]
    public async Task<IActionResult> RequestOtp([FromBody] RequestOtpRequest req, CancellationToken ct)
    {
        // "register" is still accepted on the wire: clients in the field send it,
        // and it now means the same thing Continue does — send a code, say
        // nothing about whether the address is known.
        if (OtpPurposeWire.Parse(req.Purpose) is not { } purpose)
            return BadRequest(new { error = new { code = "InvalidPurpose" } });

        // The email is written in the language the app is in. Clients that do
        // not say fall back to the browser's Accept-Language, then English.
        var language = !string.IsNullOrWhiteSpace(req.Language)
            ? req.Language
            : Request.Headers.AcceptLanguage.ToString().Split(',')[0];

        try
        {
            var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
            var result = await mediator.Send(
                new RequestOtpCommand(req.Email, req.CountryCode, req.CaptchaToken, purpose, ip, language), ct);
            return Ok(new { data = new { expires_in_seconds = result.ExpiresInSeconds } });
        }
        catch (OtpRateLimitException ex)
        {
            Response.Headers["Retry-After"] = ex.RetryAfterSeconds.ToString();
            return StatusCode(429, new { error = new { code = "RateLimitExceeded" } });
        }
        catch (AccountLockedException ex)
        {
            return Locked(ex);
        }
        catch (GeofenceDeniedException)
        {
            return StatusCode(403, new { error = new { code = "CountryDenied" } });
        }
        catch (EmailRegisteredException)
        {
            // Purpose signup only, and only while SignUpGuard is strict.
            return Conflict(new { error = new { code = "EmailRegistered" } });
        }
    }

    /// <summary>
    /// Which social sign-in providers the app should offer. A provider is on only
    /// while <c>SocialSignIn:Enabled</c> is true and its client id is set; nothing
    /// else is exposed. Not behind the <c>SocialSignIn:Enabled</c> gate: while the
    /// feature is off it answers <c>false</c>/<c>false</c> rather than 404, so the
    /// app can tell "switched off" from "older server" (which 404s).
    /// </summary>
    // GET /auth/providers
    [HttpGet("providers")]
    [AllowAnonymous]
    [SocialSignInRateLimit("providers", 60)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)] // RateLimitExceeded, Retry-After header
    public IActionResult Providers()
    {
        var enabled = SocialSignInEnabled;
        Response.Headers.CacheControl = "public, max-age=300";
        return Ok(new
        {
            data = new
            {
                apple = enabled && !string.IsNullOrWhiteSpace(configuration["Apple:ClientId"]),
                google = enabled && !string.IsNullOrWhiteSpace(configuration["Google:ClientId"]),
            },
        });
    }

    // POST /auth/google  (T073b)
    [HttpPost("google")]
    [AllowAnonymous]
    [BreakingChange("2026-12-08", "A first sign-in whose verified email already has an account no longer creates a second account: 200 linked_existing (Google-managed address) or 409 AccountLinkRequired.")]
    [SocialSignInRateLimit]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)] // CountryCodeRequired
    [ProducesResponseType(StatusCodes.Status401Unauthorized)] // invalid ID token
    [ProducesResponseType(StatusCodes.Status403Forbidden)] // CountryDenied
    [ProducesResponseType(StatusCodes.Status404NotFound)] // new account while SocialSignIn:Enabled is false, or Google not configured
    [ProducesResponseType(StatusCodes.Status409Conflict)] // AccountLinkRequired: the verified email already has an account and is neither Google-managed nor at a consumer mailbox provider (or SocialSignIn:AutoLinkVerifiedConsumerEmail is false), or the account has another Google
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)] // RateLimitExceeded, Retry-After header
    public async Task<IActionResult> Google([FromBody] OidcRequest req, CancellationToken ct)
    {
        // A first-time social sign-in creates the account, so the jurisdiction has
        // to travel with the exchange — there is no earlier step that recorded it.
        if (string.IsNullOrWhiteSpace(req.CountryCode))
            return BadRequest(new { error = new { code = "CountryCodeRequired" } });

        try
        {
            var result = await mediator.Send(
                new ExchangeGoogleTokenCommand(
                    req.IdToken, req.DeviceId, req.DeviceLabel, req.CountryCode, AllowNewAccounts: SocialSignInEnabled,
                    Language: Request.Headers.AcceptLanguage.ToString().Split(',')[0], TimeZone: req.TimeZone,
                    AutoLinkVerifiedConsumerEmail: AutoLinkVerifiedConsumerEmail), ct);
            // linked_existing: Google was just linked to the account its verified
            // address already signed in to; the app says "signed in to your existing account".
            return Ok(new { data = new { access_token = result.AccessToken, refresh_token = result.RefreshToken, user_id = result.UserId, is_new_user = result.IsNewUser, linked_existing = result.LinkedExisting } });
        }
        catch (GeofenceDeniedException)
        {
            return StatusCode(403, new { error = new { code = "CountryDenied" } });
        }
        catch (SocialSignInUnavailableException)
        {
            return NotFound();
        }
        catch (AccountLinkRequiredException ex)
        {
            return LinkRequired(ex.Offer);
        }
    }

    // POST /auth/apple  (T073b)
    [HttpPost("apple")]
    [AllowAnonymous]
    [BreakingChange("2026-12-08", "A first sign-in whose email already has an account, or whose address Apple hid, no longer creates an account: 409 AccountLinkRequired.")]
    [SocialSignInRateLimit]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)] // CountryCodeRequired
    [ProducesResponseType(StatusCodes.Status401Unauthorized)] // invalid ID token, missing or mismatched nonce
    [ProducesResponseType(StatusCodes.Status403Forbidden)] // CountryDenied
    [ProducesResponseType(StatusCodes.Status404NotFound)] // new account while SocialSignIn:Enabled is false, or Apple not configured
    [ProducesResponseType(StatusCodes.Status409Conflict)] // AccountLinkRequired: the email already has an account and is not at a consumer mailbox provider (or SocialSignIn:AutoLinkVerifiedConsumerEmail is false), the account has another Apple, or Apple hid the email
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)] // RateLimitExceeded, Retry-After header
    public async Task<IActionResult> Apple([FromBody] OidcRequest req, CancellationToken ct)
    {
        // A first-time social sign-in creates the account, so the jurisdiction has
        // to travel with the exchange — there is no earlier step that recorded it.
        if (string.IsNullOrWhiteSpace(req.CountryCode))
            return BadRequest(new { error = new { code = "CountryCodeRequired" } });

        try
        {
            var result = await mediator.Send(
                new ExchangeAppleTokenCommand(
                    req.IdToken, req.DeviceId, req.DeviceLabel, req.CountryCode, req.AuthorizationCode, req.Nonce,
                    AllowNewAccounts: SocialSignInEnabled, GivenName: req.GivenName, FamilyName: req.FamilyName,
                    Language: Request.Headers.AcceptLanguage.ToString().Split(',')[0], TimeZone: req.TimeZone,
                    AutoLinkVerifiedConsumerEmail: AutoLinkVerifiedConsumerEmail), ct);
            // linked_existing: Apple was just linked to the account its shared, verified
            // consumer address already signed in to, as for Google.
            return Ok(new { data = new { access_token = result.AccessToken, refresh_token = result.RefreshToken, user_id = result.UserId, is_new_user = result.IsNewUser, linked_existing = result.LinkedExisting } });
        }
        catch (GeofenceDeniedException)
        {
            return StatusCode(403, new { error = new { code = "CountryDenied" } });
        }
        catch (SocialSignInUnavailableException)
        {
            return NotFound();
        }
        catch (AccountLinkRequiredException ex)
        {
            return LinkRequired(ex.Offer);
        }
    }

    /// <summary>
    /// Receives Apple's server-to-server notifications for Sign in with Apple.
    /// </summary>
    /// <remarks>
    /// Anonymous by necessity: Apple's servers cannot present a Balsm credential.
    /// The signed <c>payload</c> JWT is the authentication: an RS256 signature by one of
    /// Apple's published keys, issuer <c>https://appleid.apple.com</c>, audience
    /// <c>Apple:ClientId</c>, and an <c>iat</c> no older than 7 days (Apple's retry
    /// window) and not in the future; an <c>exp</c>, if present, must not have passed.
    /// Anything else is <c>400</c>.
    /// <c>consent-revoked</c> and <c>account-delete</c> drop the stored Apple refresh
    /// token and revoke every Balsm refresh token of the user; access tokens already
    /// issued stay valid until their 15-minute expiry. Such an event older than the
    /// user's latest Apple sign-in is stale and ignored. The Balsm account and the
    /// on-device data are never deleted. <c>email-disabled</c> / <c>email-enabled</c>
    /// refresh the stored address. An unknown subject or event type still returns
    /// <c>200</c>, because Apple retries any non-2xx response. Processed whatever
    /// <c>SocialSignIn:Enabled</c> says, so users who already signed in with Apple
    /// are still cut off when they withdraw; <c>404</c> only when <c>Apple:ClientId</c>
    /// is not configured. Rate limited per IP like the sign-in exchanges
    /// (<c>429</c> + <c>Retry-After</c>).
    /// </remarks>
    [HttpPost("apple/notifications")]
    [AllowAnonymous]
    [SocialSignInRateLimit]
    [Consumes("application/json")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)] // payload missing or fails validation
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)] // Apple:ClientId not configured
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)] // RateLimitExceeded, Retry-After header
    [EndpointSummary("Receive an Apple server-to-server notification")]
    [EndpointDescription("Apple calls this when a user revokes Sign in with Apple for Balsm, deletes their Apple account, or toggles Hide-My-Email forwarding. Authenticated by the signed payload JWT only.")]
    [EndpointName("Auth_AppleServerNotification")]
    [Tags("Auth/Apple")]
    public async Task<IActionResult> AppleNotifications(
        [FromBody] AppleServerNotificationRequest req,
        [FromServices] AppleOidcValidator appleOidc,
        CancellationToken ct)
    {
        if (!appleOidc.IsConfigured)
            return Problem(statusCode: StatusCodes.Status404NotFound, title: "NotConfigured");
        if (string.IsNullOrWhiteSpace(req.Payload))
            return Problem(statusCode: StatusCodes.Status400BadRequest, title: "InvalidPayload");

        var evt = await appleOidc.ValidateServerNotificationAsync(req.Payload, ct);
        if (evt is null)
            return Problem(statusCode: StatusCodes.Status400BadRequest, title: "InvalidPayload");

        await mediator.Send(new HandleAppleServerEventCommand(evt), ct);
        return Ok();
    }

    // POST /auth/otp/verify  (T073a)
    [HttpPost("otp/verify")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(VerifyOtpResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status423Locked)]
    public async Task<IActionResult> VerifyOtp([FromBody] VerifyOtpRequest req, CancellationToken ct)
    {
        AuthTokenResult result;
        try
        {
            result = await mediator.Send(
                new VerifyOtpCommand(req.Email, req.Code, req.DeviceId, req.DeviceLabel, req.ClientAccountId), ct);
        }
        catch (AccountLockedException ex)
        {
            return Locked(ex);
        }
        return Ok(new VerifyOtpResponse(new VerifyOtpTokens(
            result.AccessToken, result.RefreshToken, result.UserId, result.IsNewUser, result.AdoptedClientId)));
    }

    // GET /auth/otp/link?t=... — the emailed magic-link target. Carries the raw
    // link token into the app; no validation here (the app POSTs the token to
    // /auth/otp/verify-link). With no Otp:WebAppUrl configured it just 302s to
    // the native custom scheme. When a Flutter-web app URL IS configured it
    // serves an interstitial that tries the native app first and falls back to
    // the web app — so the SAME link works on device and in a browser.
    [HttpGet("otp/link")]
    [AllowAnonymous]
    public IActionResult GetOtpLink([FromQuery(Name = "t")] string t, [FromQuery(Name = "p")] string? p = null)
    {
        var scheme = configuration["Otp:AppLinkScheme"] ?? "balsm";
        // `p` is passed on only when it is one of the purposes we issue: this
        // endpoint is anonymous, and it writes its input into a redirect.
        var query = $"t={Uri.EscapeDataString(t)}";
        if (OtpPurposeWire.NormalizeLinkCode(p) is { } linkCode) query += $"&p={linkCode}";
        var nativeUrl = $"{scheme}://auth/link?{query}";
        var webAppUrl = configuration["Otp:WebAppUrl"];

        if (string.IsNullOrWhiteSpace(webAppUrl))
            return Redirect(nativeUrl);

        var webUrl = $"{webAppUrl.TrimEnd('/')}/auth/link?{query}";
        var nativeJs = System.Text.Json.JsonSerializer.Serialize(nativeUrl);
        var webJs = System.Text.Json.JsonSerializer.Serialize(webUrl);
        var html = $$"""
            <!doctype html><html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Balsm — Signing in…</title></head>
            <body style="font-family:system-ui,sans-serif;text-align:center;padding:2.5rem;color:#14202b">
            <p>Signing you in…</p>
            <p><a id="cont" href={{webJs}}>Continue in browser</a></p>
            <script>
              var native = {{nativeJs}}, web = {{webJs}};
              // Try the installed app first; fall back to the web app shortly
              // after — unless the page gets hidden (the native app took over).
              var timer = setTimeout(function () { window.location.href = web; }, 1200);
              document.addEventListener('visibilitychange', function () {
                if (document.hidden) clearTimeout(timer);
              });
              window.location.href = native;
            </script></body></html>
            """;
        return Content(html, "text/html; charset=utf-8");
    }

    // POST /auth/otp/verify-link — magic-link counterpart of /auth/otp/verify.
    // Runs the same session issuance and returns the same envelope shape.
    [HttpPost("otp/verify-link")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized, "application/problem+json")]
    public async Task<IActionResult> VerifyOtpLink([FromBody] VerifyLinkRequest req, CancellationToken ct)
    {
        try
        {
            var result = await mediator.Send(
                new VerifyLinkCommand(req.Token, req.DeviceId, req.DeviceLabel), ct);
            return Ok(new
            {
                data = new
                {
                    access_token = result.AccessToken,
                    refresh_token = result.RefreshToken,
                    user_id = result.UserId,
                    is_new_user = result.IsNewUser
                }
            });
        }
        catch (UnauthorizedAccessException)
        {
            // Same ProblemDetails body ExceptionHandlingMiddleware used to send,
            // so clients see no change — only the Sentry noise goes away.
            var problem = new ProblemDetails
            {
                Status = StatusCodes.Status401Unauthorized,
                Title = "Unauthorized",
                Type = "https://httpstatuses.io/401",
            };
            problem.Extensions["correlationId"] = HttpContext.Items["CorrelationId"]?.ToString();

            return new ObjectResult(problem)
            {
                StatusCode = StatusCodes.Status401Unauthorized,
                ContentTypes = { "application/problem+json" },
            };
        }
    }

    // POST /auth/refresh  (T073c)
    [HttpPost("refresh")]
    [AllowAnonymous]
    public async Task<IActionResult> Refresh([FromBody] RefreshRequest req, CancellationToken ct)
    {
        try
        {
            var result = await mediator.Send(new RefreshTokenCommand(req.RefreshToken, req.DeviceId), ct);
            return Ok(new { data = new { access_token = result.AccessToken, refresh_token = result.RefreshToken } });
        }
        catch (Exception ex) when (ex.Message is "TokenRevoked" or "TokenNotFound")
        {
            return Unauthorized(new { error = new { code = ex.Message } });
        }
    }

    // POST /auth/sign-out  (T073c)
    [HttpPost("sign-out")]
    [Authorize]
    public async Task<IActionResult> SignOut([FromBody] SignOutRequest req, CancellationToken ct)
    {
        var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("sub") ?? Guid.Empty.ToString());
        await mediator.Send(new SignOutCommand(userId, req.DeviceId), ct);
        return Ok(new { data = new { signed_out = true } });
    }

    // POST /auth/recovery/claim  (T035bd)
    [HttpPost("recovery/claim")]
    [AllowAnonymous]
    public async Task<IActionResult> RecoveryClaim([FromBody] RecoveryClaimRequest req, CancellationToken ct)
    {
        try
        {
            var result = await mediator.Send(
                new RecoveryClaimCommand(req.Email, req.SupportToken, req.DeviceId, req.DeviceLabel), ct);
            return Ok(new { data = new { access_token = result.AccessToken, refresh_token = result.RefreshToken, user_id = result.UserId } });
        }
        catch (InvalidSupportTokenException)
        {
            return StatusCode(403, new { error = new { code = "InvalidSupportToken" } });
        }
        catch (RecoveryIdentityNotFoundException)
        {
            return NotFound(new { error = new { code = "IdentityNotFound" } });
        }
    }

    // POST /auth/password/sign-in — email + password sign-in for returning users.
    [HttpPost("password/sign-in")]
    [AllowAnonymous]
    public async Task<IActionResult> PasswordSignIn([FromBody] PasswordSignInRequest req, CancellationToken ct)
    {
        Result<AuthTokenResult> result;
        try
        {
            result = await mediator.Send(
                new PasswordSignInCommand(req.Email, req.Password, req.DeviceId, req.DeviceLabel), ct);
        }
        catch (AccountLockedException ex)
        {
            return Locked(ex);
        }
        if (result.IsFailure)
            return Unauthorized(new { error = new { code = result.Error!.Code, message = result.Error.Message } });
        var tokens = result.Value!;
        return Ok(new
        {
            data = new
            {
                access_token = tokens.AccessToken,
                refresh_token = tokens.RefreshToken,
                user_id = tokens.UserId,
                is_new_user = tokens.IsNewUser,
            }
        });
    }

    // POST /auth/password — set or change the signed-in user's password. Changing needs
    // current_password; device_id keeps the caller's own session signed in, others end.
    [HttpPost("password")]
    [Authorize]
    public async Task<IActionResult> SetPassword([FromBody] SetPasswordRequest req, CancellationToken ct)
    {
        var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("sub") ?? Guid.Empty.ToString());
        Result result;
        try
        {
            result = await mediator.Send(
                new SetPasswordCommand(userId, req.Password, req.CurrentPassword, req.DeviceId), ct);
        }
        catch (AccountLockedException ex)
        {
            return Locked(ex);
        }
        // 403, not 401: a 401 on this authenticated route would make the app refresh its
        // session and replay the request.
        if (result.IsFailure)
            return StatusCode(403, new { error = new { code = result.Error!.Code, message = result.Error.Message } });
        return Ok(new { data = new { password_set = true } });
    }

    // POST /auth/password/reset — reset a forgotten password with the emailed
    // OTP code (send it first via POST /auth/otp/request).
    [HttpPost("password/reset")]
    [AllowAnonymous]
    public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordRequest req, CancellationToken ct)
    {
        try
        {
            await mediator.Send(new ResetPasswordCommand(req.Email, req.Code, req.NewPassword), ct);
        }
        catch (AccountLockedException ex)
        {
            return Locked(ex);
        }
        return Ok(new { data = new { password_reset = true } });
    }

    /// <summary>
    /// Emails the 6-digit code that proves the existing account before an
    /// Apple/Google sign-in is linked to it.
    /// </summary>
    /// <remarks>
    /// Anonymous: the <c>ticket</c> from the sign-in's 409 <c>AccountLinkRequired</c>
    /// is the credential (ten minutes, one use). For an <c>email_match</c> ticket the
    /// code goes to the matched account and <c>email</c> is ignored. For a
    /// <c>hidden_email</c> ticket (Apple Hide My Email) <c>email</c> is the address the
    /// person says their account uses; when no account uses it nothing is sent and
    /// the answer is the same 200, so this cannot reveal which addresses have accounts.
    /// One code every 30 seconds and five per ticket (429 + <c>Retry-After</c>); 423
    /// <c>AccountLocked</c> + <c>Retry-After</c> while linking to that account is paused
    /// after three wrong codes.
    /// </remarks>
    [HttpPost("social/link/code")]
    [AllowAnonymous]
    [SocialSignInRateLimit]
    [Consumes("application/json")]
    [Produces("application/json")]
    [ProducesResponseType<SocialLinkCodeResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<SocialLinkValidationResponse>(StatusCodes.Status400BadRequest)] // InvalidTicket, InvalidEmail, InvalidLanguage
    [ProducesResponseType(StatusCodes.Status410Gone)] // LinkExpired
    [ProducesResponseType(StatusCodes.Status423Locked)] // AccountLocked, Retry-After header
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)] // RateLimitExceeded, Retry-After header
    [EndpointSummary("Send the code that proves the existing account")]
    [EndpointDescription("Step one of linking a held-back Apple/Google sign-in to an existing Balsm account: emails a 6-digit code to that account.")]
    [EndpointName("Auth_SocialLinkCode")]
    [Tags("Auth/AccountLink")]
    public async Task<IActionResult> SocialLinkCode(
        [FromBody] SocialLinkCodeRequest req, [FromServices] IValidator<SendSocialLinkCodeCommand> validator, CancellationToken ct)
    {
        var language = !string.IsNullOrWhiteSpace(req.Language)
            ? req.Language
            : Request.Headers.AcceptLanguage.ToString().Split(',')[0];
        var command = new SendSocialLinkCodeCommand(req.Ticket, req.Email, language);
        var validation = await validator.ValidateAsync(command, ct);
        if (!validation.IsValid) return Invalid(validation);
        Result<int> result;
        try
        {
            result = await mediator.Send(command, ct);
        }
        catch (OtpRateLimitException ex)
        {
            Response.Headers["Retry-After"] = ex.RetryAfterSeconds.ToString();
            return StatusCode(429, new { error = new { code = "RateLimitExceeded" } });
        }
        catch (AccountLockedException ex)
        {
            return Locked(ex);
        }
        if (result.IsFailure) return LinkFailure(result.Error!);
        return Ok(new SocialLinkCodeResponse(new SocialLinkCodeData(result.Value)));
    }

    /// <summary>
    /// Redeems the emailed code: links the Apple/Google account to the existing
    /// account and signs in to it.
    /// </summary>
    /// <remarks>
    /// Anonymous: the <c>ticket</c> is the credential. Three tries per ticket: a wrong
    /// code is 401 <c>InvalidCode</c> with <c>attempts_left</c>; the last wrong one, and
    /// any try while linking to that account is paused (15 minutes), is 423
    /// <c>AccountLocked</c> + <c>Retry-After</c>. Email sign-in keeps working meanwhile.
    /// When the account already has a different account of this provider, the code
    /// proves the account holder and the new one replaces it (an old Apple grant is
    /// revoked first). 409 <c>IdentityInUse</c> when the Apple/Google account was
    /// meanwhile connected elsewhere; 410 <c>LinkExpired</c> for an unknown, used or
    /// expired ticket. On success the account is emailed a heads-up naming the
    /// provider and the device.
    /// </remarks>
    [HttpPost("social/link/verify")]
    [AllowAnonymous]
    [SocialSignInRateLimit]
    [Consumes("application/json")]
    [Produces("application/json")]
    [ProducesResponseType<SocialSessionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<SocialLinkValidationResponse>(StatusCodes.Status400BadRequest)] // InvalidTicket, InvalidCodeFormat, DeviceIdRequired, InvalidDeviceLabel, InvalidTimeZone
    [ProducesResponseType(StatusCodes.Status401Unauthorized)] // InvalidCode + attempts_left
    [ProducesResponseType(StatusCodes.Status409Conflict)] // IdentityInUse
    [ProducesResponseType(StatusCodes.Status410Gone)] // LinkExpired
    [ProducesResponseType(StatusCodes.Status423Locked)] // AccountLocked, Retry-After header
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)] // RateLimitExceeded, Retry-After header
    [EndpointSummary("Link the Apple/Google account to the existing account")]
    [EndpointDescription("Step two of linking: checks the emailed code, connects the provider to the existing account and returns its session.")]
    [EndpointName("Auth_SocialLinkVerify")]
    [Tags("Auth/AccountLink")]
    public async Task<IActionResult> SocialLinkVerify(
        [FromBody] SocialLinkVerifyRequest req, [FromServices] IValidator<VerifySocialLinkCommand> validator, CancellationToken ct)
    {
        var command = new VerifySocialLinkCommand(req.Ticket, req.Code, req.DeviceId, req.DeviceLabel, req.TimeZone);
        var validation = await validator.ValidateAsync(command, ct);
        if (!validation.IsValid) return Invalid(validation);
        Result<AuthTokenResult> result;
        try
        {
            result = await mediator.Send(command, ct);
        }
        catch (SocialLinkCodeRejected ex)
        {
            return Unauthorized(new { error = new { code = AuthErrors.InvalidCode.Code, attempts_left = ex.AttemptsLeft } });
        }
        catch (AccountLockedException ex)
        {
            return Locked(ex);
        }
        if (result.IsFailure) return LinkFailure(result.Error!);
        return Ok(Session(result.Value!));
    }

    /// <summary>
    /// Creates a separate account from a held-back Apple/Google sign-in, as a first
    /// sign-in with an unknown email would, and signs in to it.
    /// </summary>
    /// <remarks>
    /// Anonymous: the <c>ticket</c> is the credential, used once. The existing account
    /// is not touched; its email keeps signing in to it, so the new account gets no
    /// email sign-in when the mailbox is taken. 404 while <c>SocialSignIn:Enabled</c> is
    /// false; 409 <c>IdentityInUse</c> when the Apple/Google account was meanwhile
    /// connected elsewhere; 410 <c>LinkExpired</c>.
    /// </remarks>
    [HttpPost("social/link/separate")]
    [AllowAnonymous]
    [SocialSignInRateLimit]
    [Consumes("application/json")]
    [Produces("application/json")]
    [ProducesResponseType<SocialSessionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<SocialLinkValidationResponse>(StatusCodes.Status400BadRequest)] // InvalidTicket, DeviceIdRequired, InvalidDeviceLabel
    [ProducesResponseType(StatusCodes.Status404NotFound)] // SocialSignIn:Enabled is false
    [ProducesResponseType(StatusCodes.Status409Conflict)] // IdentityInUse
    [ProducesResponseType(StatusCodes.Status410Gone)] // LinkExpired
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)] // RateLimitExceeded, Retry-After header
    [EndpointSummary("Create a separate account instead of linking")]
    [EndpointDescription("The alternative to linking: creates a new, empty account for the held-back Apple/Google sign-in and returns its session.")]
    [EndpointName("Auth_SocialLinkSeparate")]
    [Tags("Auth/AccountLink")]
    public async Task<IActionResult> SocialLinkSeparate(
        [FromBody] SocialLinkSeparateRequest req, [FromServices] IValidator<CreateSeparateSocialAccountCommand> validator,
        CancellationToken ct)
    {
        var command = new CreateSeparateSocialAccountCommand(req.Ticket, req.DeviceId, req.DeviceLabel, SocialSignInEnabled);
        var validation = await validator.ValidateAsync(command, ct);
        if (!validation.IsValid) return Invalid(validation);
        Result<AuthTokenResult> result;
        try
        {
            result = await mediator.Send(command, ct);
        }
        catch (SocialSignInUnavailableException)
        {
            return NotFound();
        }
        if (result.IsFailure) return LinkFailure(result.Error!);
        return Ok(Session(result.Value!));
    }

    // 409 AccountLinkRequired: the sign-in was held back; the app offers link or separate.
    private ObjectResult LinkRequired(AccountLinkOffer offer) =>
        Conflict(new { error = new { code = "AccountLinkRequired", link = offer } });

    private ObjectResult LinkFailure(Error error) => error.Code switch
    {
        "LinkExpired" => StatusCode(410, new { error = new { code = error.Code } }),
        "InvalidEmail" => BadRequest(new { error = new { code = error.Code } }),
        _ => Conflict(new { error = new { code = error.Code } }),
    };

    // 400 in the controller's usual shape: error.code is the first failure's code, and
    // error.fields lists every failure at once (field, code, message).
    private BadRequestObjectResult Invalid(ValidationResult validation) =>
        BadRequest(new SocialLinkValidationResponse(new SocialLinkValidationError(
            validation.Errors[0].ErrorCode,
            validation.Errors
                .Select(e => new SocialLinkFieldError(JsonNamingPolicy.SnakeCaseLower.ConvertName(e.PropertyName), e.ErrorCode, e.ErrorMessage))
                .ToList())));

    private static SocialSessionResponse Session(AuthTokenResult tokens) =>
        new(new SocialSessionTokens(tokens.AccessToken, tokens.RefreshToken, tokens.UserId, tokens.IsNewUser));

    // 423 with Retry-After: too many failed attempts for this address, from a
    // code request, code verify, password reset or password sign-in. The apps
    // count down from Retry-After.
    private ObjectResult Locked(AccountLockedException ex)
    {
        var seconds = Math.Max(1, (int)Math.Ceiling((ex.LockedUntil - DateTime.UtcNow).TotalSeconds));
        Response.Headers["Retry-After"] = seconds.ToString();
        return StatusCode(423, new { error = new { code = "AccountLocked", message = AuthErrors.LockedMessage(seconds) } });
    }
}

/// <param name="Language">The app's language (<c>ar</c>, <c>en</c>, <c>ar-EG</c>); picks the email's language.</param>
public sealed record RequestOtpRequest(
    string Email, string CountryCode, string? CaptchaToken, string Purpose, string? Language = null);
/// <summary>
/// Native social sign-in exchange. Apple only: <c>Nonce</c> is the raw value whose
/// SHA-256 hex must match the ID token's <c>nonce</c> claim (else 401), and
/// <c>AuthorizationCode</c> is exchanged for an Apple refresh token kept for
/// revocation at account deletion (a failed exchange does not fail sign-in).
/// Google ignores both. <c>CountryCode</c>
/// is optional in the schema so an omitted key reaches the action's own
/// CountryCodeRequired check (400) instead of MVC's generic implicit-required 400.
/// Apple only: <c>GivenName</c> / <c>FamilyName</c> are the name Apple gives the app on
/// the first authorization (it is not in the ID token); saved to the profile when the
/// sign-in creates the account, or links to an existing account that has no name yet.
/// Google's name comes from its ID token instead.
/// </summary>
public sealed record OidcRequest(
    string IdToken,
    Guid DeviceId,
    string DeviceLabel,
    string? CountryCode = null,
    string? AuthorizationCode = null,
    string? Nonce = null,
    [property: Description("Apple only: given name from the first authorization; saved for a new account, or a linked account with no name yet")]
    string? GivenName = null,
    [property: Description("Apple only: family name from the first authorization; saved for a new account, or a linked account with no name yet")]
    string? FamilyName = null,
    [property: Description("The device's IANA time zone (e.g. Africa/Cairo); the time shown in a provider-linked email")]
    string? TimeZone = null);
/// <summary>Body Apple POSTs to <c>/auth/apple/notifications</c>.</summary>
/// <param name="Payload">Apple-signed JWT whose <c>events</c> claim describes the event. Never logged.</param>
public sealed record AppleServerNotificationRequest(string? Payload);
public sealed record VerifyOtpRequest(
    string Email, string Code, Guid DeviceId, string DeviceLabel,
    [property: Description("Offline-created account id (UUIDv7). Adopted only for a new email when unused.")]
    Guid? ClientAccountId = null);
/// <summary>Body of a successful <c>POST /auth/otp/verify</c>.</summary>
public sealed record VerifyOtpResponse(VerifyOtpTokens Data);

/// <summary>Session for the verified email. <c>adopted_client_id</c> is false for an
/// existing email, when no id was sent, or when the id was not free.</summary>
public sealed record VerifyOtpTokens(
    string AccessToken,
    string RefreshToken,
    Guid UserId,
    [property: Description("True when this verify created the account.")]
    bool IsNewUser,
    [property: Description("True when the account was created under the request's client_account_id.")]
    bool AdoptedClientId);

public sealed record VerifyLinkRequest(string Token, Guid DeviceId, string DeviceLabel);
public sealed record RefreshRequest(string RefreshToken, Guid DeviceId);
public sealed record SignOutRequest(Guid DeviceId);
public sealed record RecoveryClaimRequest(string Email, string SupportToken, Guid DeviceId, string DeviceLabel);
public sealed record PasswordSignInRequest(string Email, string Password, Guid DeviceId, string DeviceLabel);
public sealed record SetPasswordRequest(string Password, string? CurrentPassword = null, Guid? DeviceId = null);
public sealed record ResetPasswordRequest(string Email, string Code, string NewPassword);

/// <param name="Ticket">The <c>link.ticket</c> from the sign-in's 409 <c>AccountLinkRequired</c>.</param>
/// <param name="Email">Hidden-email tickets only: the address the existing account signs in with.</param>
/// <param name="Language">The app's language (<c>ar</c>, <c>en</c>); picks the email's language.</param>
public sealed record SocialLinkCodeRequest(string Ticket, string? Email = null, string? Language = null);

/// <summary>Body of a successful <c>POST /auth/social/link/code</c>.</summary>
public sealed record SocialLinkCodeResponse(SocialLinkCodeData Data);

/// <param name="ExpiresInSeconds">Seconds left to enter the code (the ticket's remaining life).</param>
public sealed record SocialLinkCodeData(int ExpiresInSeconds);

/// <param name="Ticket">The <c>link.ticket</c> from the sign-in's 409.</param>
/// <param name="Code">The 6-digit code from the email, as typed or pasted.</param>
/// <param name="TimeZone">The device's IANA time zone (e.g. <c>Africa/Cairo</c>); the time shown in the heads-up email.</param>
public sealed record SocialLinkVerifyRequest(string Ticket, string Code, Guid DeviceId, string DeviceLabel, string? TimeZone = null);

/// <param name="Ticket">The <c>link.ticket</c> from the sign-in's 409.</param>
public sealed record SocialLinkSeparateRequest(string Ticket, Guid DeviceId, string DeviceLabel);

/// <summary>Body of a successful link or separate-account request.</summary>
public sealed record SocialSessionResponse(SocialSessionTokens Data);

/// <summary>The session for the linked (or new) account.</summary>
/// <param name="IsNewUser">True after <c>separate</c>, which creates the account; false after a link.</param>
public sealed record SocialSessionTokens(string AccessToken, string RefreshToken, Guid UserId, bool IsNewUser);

/// <summary>400 from an account-link endpoint whose request is malformed.</summary>
public sealed record SocialLinkValidationResponse(SocialLinkValidationError Error);

/// <param name="Code">The first failure's code (<c>InvalidTicket</c>, <c>InvalidCodeFormat</c>, <c>InvalidEmail</c>,
/// <c>DeviceIdRequired</c>, <c>InvalidDeviceLabel</c>, <c>InvalidLanguage</c>, <c>InvalidTimeZone</c>).</param>
/// <param name="Fields">Every failure at once.</param>
public sealed record SocialLinkValidationError(string Code, IReadOnlyList<SocialLinkFieldError> Fields);

/// <param name="Field">The request field, snake_case (<c>ticket</c>, <c>code</c>, <c>device_label</c>).</param>
/// <param name="Code">Machine-readable reason.</param>
/// <param name="Message">Human-readable reason, English.</param>
public sealed record SocialLinkFieldError(string Field, string Code, string Message);
