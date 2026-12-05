using Balsm.Deletion.Application.Commands;
using Balsm.Infrastructure.Auth;
using Balsm.Infrastructure.Configuration;
using Balsm.SharedKernel.Contracts;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Configuration;
using System.Net;
using System.Security.Claims;
using System.Text.Json.Serialization;

namespace Balsm.Deletion.Api.Controllers;

[ApiController]
[Route("deletion")]
[Authorize]
public sealed class DeletionController(IMediator mediator, IConfiguration configuration) : ControllerBase
{
    private Guid CurrentUserId => Guid.Parse(
        User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub") ?? Guid.Empty.ToString());

    /// <summary>The configured grace period (<c>Deletion:GracePeriod</c>) in words, e.g. "7 days".</summary>
    private string GracePeriodText => DeletionEmail.Duration(DeletionOptions.From(configuration).GracePeriod, "en");

    /// <summary>Requests deletion of the caller's account.</summary>
    /// <remarks>
    /// Requires re-authentication (<c>reauth</c>) unless the account is
    /// device-only; a 403 <c>ReauthRequired</c> lists the account's
    /// <c>methods</c>. The email is written in the language of <c>Accept-Language</c>
    /// (<c>ar*</c> → Arabic, otherwise English). <c>confirmation</c>: <c>"email"</c>
    /// = a single-use link was emailed and the grace period starts when it is
    /// confirmed (<c>grace_until</c> is null until then); <c>"none"</c> = the grace
    /// period started now. The country recorded is the account's own; a client
    /// may name a reason, never the country.
    /// </remarks>
    /// <response code="200">Requested.</response>
    /// <response code="403"><c>ReauthRequired</c> (no proof sent; lists <c>methods</c>) or <c>ReauthFailed</c>.</response>
    /// <response code="429">Too many failed re-authentications (5 per 15 minutes); <c>Retry-After</c>.</response>
    [HttpPost("intake")]
    [EndpointName("Deletion_Intake")]
    [EndpointSummary("Request deletion of the caller's account")]
    [ProducesResponseType<IntakeResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ReauthErrorResponse>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Intake(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] IntakeRequest? req, CancellationToken ct)
    {
        if (await ReauthGateAsync(req?.Reauth, ct) is { } denied) return denied;

        var result = await mediator.Send(
            new IntakeDeletionCommand(CurrentUserId, req?.CountryCode, req?.ReasonCode, RequestLanguage()), ct);
        return Ok(new IntakeResponse(new IntakeData(result.GraceUntil, result.Confirmation)));
    }

    /// <summary>Where the caller's deletion request stands.</summary>
    /// <remarks>
    /// <c>state</c>: <c>none</c>, <c>awaiting_email_confirmation</c> (with the
    /// masked address the link went to and when it expires) or <c>scheduled</c>
    /// (with <c>grace_until</c>). Never returns the full email address.
    /// </remarks>
    [HttpGet("/account/deletion/status")]
    [EndpointName("Deletion_Status")]
    [EndpointSummary("Get the caller's account-deletion status")]
    [ProducesResponseType<DeletionStatusResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Status(CancellationToken ct) =>
        Ok(DeletionStatusResponse.From(await mediator.Send(new GetDeletionStatusQuery(CurrentUserId), ct)));

    /// <summary>Emails a new confirmation link for the pending request.</summary>
    /// <remarks>The previous link stops working (410). At most 3 per hour per user. Same language as the request.</remarks>
    /// <response code="200">Sent; the new status.</response>
    /// <response code="404"><c>NoPendingConfirmation</c>: nothing is awaiting email confirmation.</response>
    /// <response code="429">More than 3 resends in an hour; <c>Retry-After</c>.</response>
    [HttpPost("/account/deletion/resend")]
    [EndpointName("Deletion_Resend")]
    [EndpointSummary("Resend the account-deletion confirmation email")]
    [ProducesResponseType<DeletionStatusResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Resend(CancellationToken ct)
    {
        var result = await mediator.Send(new ResendDeletionConfirmationCommand(CurrentUserId), ct);
        return result.Outcome switch
        {
            ResendDeletionOutcome.Resent => Ok(DeletionStatusResponse.From(result.Status!)),
            ResendDeletionOutcome.RateLimited => TooManyRequests(result.RetryAfterSeconds),
            _ => NotFound(new ErrorResponse(new ErrorBody("NoPendingConfirmation"))),
        };
    }

    /// <summary>Emails the caller a code to re-authenticate a deletion with (<c>email_code</c>).</summary>
    /// <remarks>
    /// Sends a single-use six-digit code (10 minutes) to the account's email:
    /// its email identity, else the Apple/Google sign-in email (an Apple private
    /// relay address included). In the language of <c>Accept-Language</c>
    /// (<c>ar*</c> → Arabic, otherwise English); the email carries no sign-in
    /// link. A new code replaces the previous one. Then send
    /// <c>{"reauth":{"method":"email_code","code":"123456"}}</c> with intake or
    /// immediate; wrong codes count towards the 5-per-15-minutes re-auth limit.
    /// </remarks>
    /// <response code="200">Sent; the masked address and the code's lifetime.</response>
    /// <response code="404"><c>NoEmailOnFile</c>: the account has no email address.</response>
    /// <response code="429">More than 3 codes in 15 minutes; <c>Retry-After</c>.</response>
    [HttpPost("/account/deletion/reauth-code")]
    [EndpointName("Deletion_SendReauthCode")]
    [EndpointSummary("Email a re-authentication code before deleting the account")]
    [ProducesResponseType<ReauthCodeResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> SendReauthCode(CancellationToken ct)
    {
        var result = await mediator.Send(new SendDeletionReauthCodeCommand(CurrentUserId, RequestLanguage()), ct);
        return result.Outcome switch
        {
            DeletionReauthCodeOutcome.Sent => Ok(new ReauthCodeResponse(new ReauthCodeData(result.SentTo!, result.ExpiresInSeconds))),
            DeletionReauthCodeOutcome.RateLimited => TooManyRequests(result.RetryAfterSeconds),
            _ => NotFound(new ErrorResponse(new ErrorBody("NoEmailOnFile"))),
        };
    }

    /// <summary>Drops the caller's unconfirmed (awaiting email) deletion request.</summary>
    /// <remarks>The emailed link stops working. A scheduled deletion is cancelled with <c>POST /deletion/cancel</c> instead.</remarks>
    [HttpPost("/account/deletion/cancel-pending")]
    [EndpointName("Deletion_CancelPending")]
    [EndpointSummary("Cancel an account-deletion request still awaiting email confirmation")]
    [ProducesResponseType<DeletionStatusResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> CancelPending(CancellationToken ct) =>
        Ok(DeletionStatusResponse.From(await mediator.Send(new CancelPendingDeletionCommand(CurrentUserId), ct)));

    /// <summary>Landing page for the emailed deletion-confirmation link.</summary>
    /// <remarks>
    /// Anonymous; the link token is the credential. GET changes nothing (mail
    /// scanners prefetch links): it shows a button that POSTs the token.
    /// <c>t</c> is the older name of <c>token</c>.
    /// </remarks>
    [HttpGet("confirm")]
    [AllowAnonymous]
    [EndpointName("Deletion_ConfirmPage")]
    [EndpointSummary("Deletion confirmation link landing page")]
    [Produces("text/html")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult ConfirmPage([FromQuery] string? token, [FromQuery] string? t) =>
        Page("Delete your Balsm account?",
            $"""
            <p>Confirm that you want to delete your Balsm account. You then have {GracePeriodText} to cancel in the app.</p>
            {Button("confirm", token ?? t, "Delete my account", "#b42318")}
            """, StatusCodes.Status200OK);

    /// <summary>Redeems the emailed deletion-confirmation token.</summary>
    /// <remarks>
    /// Anonymous; the single-use token (24h) is the credential, in the query
    /// (<c>token</c>, or the older <c>t</c>) or a JSON body <c>{"token": "…"}</c>.
    /// Starts the normal grace period. Expired, used or unknown tokens answer 410.
    /// Answers JSON when the request sends or accepts <c>application/json</c> (the
    /// app, from the universal link), otherwise an HTML page. Rate-limited per IP.
    /// </remarks>
    /// <response code="200">Deletion scheduled.</response>
    /// <response code="410"><c>LinkExpired</c> or <c>LinkInvalid</c> (used or unknown).</response>
    /// <response code="429">Too many attempts.</response>
    [HttpPost("confirm")]
    [AllowAnonymous]
    [DeletionConfirmRateLimit]
    [EndpointName("Deletion_Confirm")]
    [EndpointSummary("Confirm an account-deletion request from the emailed link")]
    [Produces("application/json", "text/html")]
    [ProducesResponseType<DeletionStatusResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status410Gone)]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Confirm([FromQuery] string? token, [FromQuery] string? t, CancellationToken ct)
    {
        var linkToken = token ?? t ?? await JsonBodyTokenAsync(ct);
        var result = await mediator.Send(new ConfirmDeletionCommand(linkToken ?? string.Empty), ct);
        var json = WantsJson();
        return result.Outcome switch
        {
            DeletionConfirmOutcome.Confirmed => json
                ? Ok(DeletionStatusResponse.From(new DeletionStatus(DeletionStates.Scheduled, null, null, result.GraceUntil)))
                : Page("Account deletion scheduled",
                    $"<p>Your account will be deleted in {GracePeriodText}. Open the Balsm app to cancel before then.</p>",
                    StatusCodes.Status200OK),
            DeletionConfirmOutcome.Expired => json
                ? Gone("LinkExpired")
                : Page("This link has expired",
                    "<p>Request account deletion again from the Balsm app to get a new link.</p>",
                    StatusCodes.Status410Gone),
            _ => json
                ? Gone("LinkInvalid")
                : Page("This link is not valid",
                    "<p>It may have been used already. Request account deletion again from the Balsm app if needed.</p>",
                    StatusCodes.Status410Gone),
        };
    }

    /// <summary>Landing page for the email's "Didn't request this?" cancel link.</summary>
    /// <remarks>Anonymous; changes nothing (mail scanners prefetch links): it shows a button that POSTs the token.</remarks>
    [HttpGet("cancel")]
    [AllowAnonymous]
    [EndpointName("Deletion_CancelPage")]
    [EndpointSummary("Deletion cancel link landing page")]
    [Produces("text/html")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult CancelPage([FromQuery] string? token) =>
        Page("Keep your Balsm account?",
            $"""
            <p>Cancel the request to delete your Balsm account. Nothing will be deleted.</p>
            {Button("cancel", token, "Keep my account", "#1283FF")}
            <p style="font-size:.9rem;color:#4a5865">If you did not ask to delete your account, change your password in the Balsm app.</p>
            """, StatusCodes.Status200OK);

    /// <summary>Cancels a deletion: from the emailed link (anonymous, with <c>token</c>) or during the grace period (signed in).</summary>
    /// <remarks>
    /// With a <c>token</c> (query or JSON body): anonymous; drops the request still
    /// awaiting email confirmation, so the confirm link stops working
    /// (<c>200</c>; <c>410</c> <c>LinkExpired</c>/<c>LinkInvalid</c>); JSON or HTML
    /// as for <c>POST /deletion/confirm</c>. Without a token: requires a signed-in
    /// caller and cancels their scheduled deletion during the grace period
    /// (<c>409 CancellationFailed</c> when there is none). Rate-limited per IP.
    /// </remarks>
    [HttpPost("cancel")]
    [AllowAnonymous]
    [DeletionConfirmRateLimit]
    [EndpointName("Deletion_Cancel")]
    [EndpointSummary("Cancel an account deletion (grace period, or the emailed cancel link)")]
    [Produces("application/json", "text/html")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status410Gone)]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Cancel([FromQuery] string? token, CancellationToken ct)
    {
        var linkToken = token ?? await JsonBodyTokenAsync(ct);
        if (!string.IsNullOrWhiteSpace(linkToken))
            return await CancelByLinkAsync(linkToken, ct);

        if (User.Identity?.IsAuthenticated != true) return Unauthorized();
        try
        {
            await mediator.Send(new CancelDeletionCommand(CurrentUserId), ct);
            return Ok(new { data = new { cancelled = true } });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = new { code = "CancellationFailed", message = ex.Message } });
        }
    }

    private async Task<IActionResult> CancelByLinkAsync(string token, CancellationToken ct)
    {
        var outcome = await mediator.Send(new CancelDeletionByLinkCommand(token), ct);
        var json = WantsJson();
        return outcome switch
        {
            DeletionLinkCancelOutcome.Cancelled => json
                ? Ok(DeletionStatusResponse.From(DeletionStatus.None))
                : Page("Your account is safe",
                    "<p>The deletion request is cancelled and nothing will be deleted. If you did not make it, change your password in the Balsm app.</p>",
                    StatusCodes.Status200OK),
            DeletionLinkCancelOutcome.Expired => json
                ? Gone("LinkExpired")
                : Page("This link has expired",
                    "<p>The deletion request expired on its own; nothing will be deleted.</p>",
                    StatusCodes.Status410Gone),
            _ => json
                ? Gone("LinkInvalid")
                : Page("This link is not valid",
                    "<p>The request may already be confirmed or cancelled. Open the Balsm app to check.</p>",
                    StatusCodes.Status410Gone),
        };
    }

    /// <summary>Deletes the caller's account now, skipping the grace period.</summary>
    /// <remarks>
    /// Dev/staging only: offered when <c>Deletion:AllowImmediate</c> is true
    /// (default false; never set in production), otherwise 404. Requires an
    /// authenticated user and re-authentication (<c>reauth</c>, as for intake);
    /// acts only on the caller's own account. Runs the same per-account erasure
    /// as the nightly purge; a failed Apple revoke is recorded as failed_final and
    /// does not block the deletion.
    /// </remarks>
    /// <response code="204">The account is erased.</response>
    /// <response code="401">No valid access token.</response>
    /// <response code="403"><c>ReauthRequired</c> (lists <c>methods</c>) or <c>ReauthFailed</c>.</response>
    /// <response code="404">This server does not offer immediate deletion.</response>
    /// <response code="429">Too many failed re-authentications; <c>Retry-After</c>.</response>
    /// <response code="500">The account's auth data could not be erased; the account was kept.</response>
    [HttpPost("immediate")]
    [EndpointName("Deletion_Immediate")]
    [EndpointSummary("Delete the caller's account immediately (dev/staging only)")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ReauthErrorResponse>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ErrorResponse>(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> Immediate(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ImmediateDeletionRequest? req, CancellationToken ct)
    {
        if (!configuration.GetValue("Deletion:AllowImmediate", false))
            return Problem(statusCode: StatusCodes.Status404NotFound, title: "Immediate deletion is not offered by this server");

        if (await ReauthGateAsync(req?.Reauth, ct) is { } denied) return denied;

        var purged = await mediator.Send(new DeleteAccountImmediatelyCommand(CurrentUserId), ct);
        return purged
            ? NoContent()
            : Problem(statusCode: StatusCodes.Status500InternalServerError, title: "The account could not be erased");
    }

    private async Task<IActionResult?> ReauthGateAsync(ReauthRequest? reauth, CancellationToken ct)
    {
        var proof = reauth is null
            ? null
            : new ReauthProof(reauth.Method, reauth.Password, reauth.IdToken, reauth.Nonce, reauth.Code);
        var result = await mediator.Send(new VerifyDeletionReauthCommand(CurrentUserId, proof), ct);
        return result.Decision switch
        {
            DeletionReauthDecision.Allowed => null,
            DeletionReauthDecision.Required => StatusCode(StatusCodes.Status403Forbidden,
                new ReauthErrorResponse(new ReauthErrorBody("ReauthRequired", result.Methods ?? []))),
            DeletionReauthDecision.RateLimited => TooManyRequests(result.RetryAfterSeconds),
            _ => StatusCode(StatusCodes.Status403Forbidden, new ReauthErrorResponse(new ReauthErrorBody("ReauthFailed"))),
        };
    }

    // "ar", "ar-EG", "ar-EG,en;q=0.8" → Arabic; anything else English.
    private string? RequestLanguage() => Request.Headers.AcceptLanguage.ToString().Split(',')[0].Trim() is { Length: > 0 } tag ? tag : null;

    private bool WantsJson() =>
        Request.HasJsonContentType() ||
        Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase);

    private async Task<string?> JsonBodyTokenAsync(CancellationToken ct)
    {
        if (!Request.HasJsonContentType()) return null;
        try
        {
            var body = await Request.ReadFromJsonAsync<LinkTokenRequest>(ct);
            return body?.Token;
        }
        catch (System.Text.Json.JsonException)
        {
            return null; // an empty or malformed body carries no token
        }
    }

    private ObjectResult TooManyRequests(int retryAfterSeconds)
    {
        Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return StatusCode(StatusCodes.Status429TooManyRequests, new ErrorResponse(new ErrorBody("RateLimitExceeded")));
    }

    private ObjectResult Gone(string code) => StatusCode(StatusCodes.Status410Gone, new ErrorResponse(new ErrorBody(code)));

    private static string Button(string action, string? token, string label, string colour)
    {
        var encoded = WebUtility.HtmlEncode(Uri.EscapeDataString(token ?? string.Empty));
        return $"""
            <form method="post" action="{action}?token={encoded}"><button type="submit"
              style="background:{colour};color:#fff;border:0;border-radius:8px;padding:.8rem 1.4rem;font-size:1rem">{label}</button></form>
            """;
    }

    private static ContentResult Page(string title, string body, int status) => new()
    {
        StatusCode = status,
        ContentType = "text/html; charset=utf-8",
        Content = $$"""
            <!doctype html><html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <meta name="referrer" content="no-referrer">
            <title>Balsm — {{title}}</title></head>
            <body style="font-family:system-ui,sans-serif;text-align:center;padding:2.5rem;color:#14202b">
            <h1 style="font-size:1.3rem">{{title}}</h1>{{body}}</body></html>
            """,
    };
}

/// <summary>Proof of a recent sign-in. Never logged.</summary>
/// <param name="Method">One of the <c>methods</c> a 403 <c>ReauthRequired</c> lists: <c>password</c>, <c>apple</c>, <c>google</c> or <c>email_code</c>.</param>
/// <param name="Password">For <c>password</c>.</param>
/// <param name="IdToken">For <c>apple</c> / <c>google</c>: a fresh ID token whose <c>sub</c> is one of the account's identities.</param>
/// <param name="Nonce">For <c>apple</c>: the raw nonce; the token's <c>nonce</c> claim must be its SHA-256 hex.</param>
/// <param name="Code">For <c>email_code</c>: the six-digit code from <c>POST /account/deletion/reauth-code</c>. Single use.</param>
public sealed record ReauthRequest(
    string? Method, string? Password = null, string? IdToken = null, string? Nonce = null, string? Code = null)
{
    public override string ToString() => $"ReauthRequest {{ Method = {Method} }}";
}

/// <param name="CountryCode">Accepted for older clients and ignored when the account has a country.</param>
/// <param name="Reauth">Required unless the account is device-only.</param>
public sealed record IntakeRequest(string? CountryCode = null, string? ReasonCode = null, ReauthRequest? Reauth = null);

/// <param name="Reauth">Required unless the account is device-only.</param>
public sealed record ImmediateDeletionRequest(ReauthRequest? Reauth = null);

/// <summary>The emailed link token, for the app's JSON calls.</summary>
public sealed record LinkTokenRequest(string? Token)
{
    public override string ToString() => "LinkTokenRequest { }";
}

public sealed record IntakeData(DateTime? GraceUntil, string Confirmation);
public sealed record IntakeResponse(IntakeData Data);

/// <param name="State"><c>none</c>, <c>awaiting_email_confirmation</c> or <c>scheduled</c>.</param>
/// <param name="EmailSentTo">Masked address, e.g. <c>m***@g***.com</c>; null unless awaiting email confirmation.</param>
/// <param name="ExpiresAt">When the emailed link expires; null unless awaiting email confirmation.</param>
/// <param name="GraceUntil">End of the grace period; null unless scheduled.</param>
public sealed record DeletionStatusData(string State, string? EmailSentTo, DateTime? ExpiresAt, DateTime? GraceUntil);

public sealed record DeletionStatusResponse(DeletionStatusData Data)
{
    public static DeletionStatusResponse From(DeletionStatus s) =>
        new(new DeletionStatusData(s.State, s.EmailSentTo, s.ExpiresAt, s.GraceUntil));
}

/// <param name="SentTo">Masked address the code went to, e.g. <c>m***@p***.com</c>.</param>
/// <param name="ExpiresInSeconds">The code's lifetime (600).</param>
public sealed record ReauthCodeData(string SentTo, int ExpiresInSeconds);
public sealed record ReauthCodeResponse(ReauthCodeData Data);

public sealed record ErrorBody(string Code);
public sealed record ErrorResponse(ErrorBody Error);

/// <param name="Code"><c>ReauthRequired</c> or <c>ReauthFailed</c>.</param>
/// <param name="Methods">
/// With <c>ReauthRequired</c> only: what this account can re-authenticate with, in this order —
/// <c>password</c> (an email identity with a password), <c>apple</c>, <c>google</c> (linked identities),
/// <c>email_code</c> (any email on file, an Apple/Google sign-in email included). Absent otherwise.
/// </param>
public sealed record ReauthErrorBody(
    string Code,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Methods = null);
public sealed record ReauthErrorResponse(ReauthErrorBody Error);
