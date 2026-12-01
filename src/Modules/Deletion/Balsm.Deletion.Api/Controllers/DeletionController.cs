using Balsm.Deletion.Application.Commands;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Configuration;
using System.Security.Claims;

namespace Balsm.Deletion.Api.Controllers;

[ApiController]
[Route("deletion")]
[Authorize]
public sealed class DeletionController(IMediator mediator, IConfiguration configuration) : ControllerBase
{
    private Guid CurrentUserId => Guid.Parse(
        User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub") ?? Guid.Empty.ToString());

    // The body is optional, and so is everything in it: the apps send none.
    // The country recorded with the deletion is the account's own; a client
    // may name a reason, never the country.
    [HttpPost("intake")]
    public async Task<IActionResult> Intake(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] IntakeRequest? req, CancellationToken ct)
    {
        var result = await mediator.Send(new IntakeDeletionCommand(CurrentUserId, req?.CountryCode, req?.ReasonCode), ct);
        // confirmation: "email" = a single-use link was emailed and the grace
        // period starts when it is confirmed (grace_until is null until then);
        // "none" = the grace period started now.
        return Ok(new { data = new { grace_until = result.GraceUntil, confirmation = result.Confirmation } });
    }

    /// <summary>Landing page for the emailed deletion-confirmation link.</summary>
    /// <remarks>
    /// Anonymous; the link token is the credential. GET changes nothing (mail
    /// scanners prefetch links): it shows a button that POSTs the token.
    /// </remarks>
    [HttpGet("confirm")]
    [AllowAnonymous]
    [EndpointName("Deletion_ConfirmPage")]
    [EndpointSummary("Deletion confirmation link landing page")]
    [Produces("text/html")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult ConfirmPage([FromQuery(Name = "t")] string? t)
    {
        var token = System.Net.WebUtility.HtmlEncode(Uri.EscapeDataString(t ?? string.Empty));
        return Page("Delete your Balsm account?",
            $"""
            <p>Confirm that you want to delete your Balsm account. You then have 7 days to cancel in the app.</p>
            <form method="post" action="confirm?t={token}"><button type="submit"
              style="background:#b42318;color:#fff;border:0;border-radius:8px;padding:.8rem 1.4rem;font-size:1rem">Delete my account</button></form>
            """, StatusCodes.Status200OK);
    }

    /// <summary>Redeems the emailed deletion-confirmation token.</summary>
    /// <remarks>
    /// Anonymous; the single-use token (24h) is the credential. Starts the
    /// normal grace period. Expired, used or unknown tokens answer 410.
    /// Rate-limited per IP.
    /// </remarks>
    /// <response code="200">Deletion scheduled.</response>
    /// <response code="410">The link is expired, already used, or unknown.</response>
    /// <response code="429">Too many attempts.</response>
    [HttpPost("confirm")]
    [AllowAnonymous]
    [DeletionConfirmRateLimit]
    [EndpointName("Deletion_Confirm")]
    [EndpointSummary("Confirm an account-deletion request from the emailed link")]
    [Produces("text/html")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status410Gone)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Confirm([FromQuery(Name = "t")] string? t, CancellationToken ct)
    {
        var outcome = await mediator.Send(new ConfirmDeletionCommand(t ?? string.Empty), ct);
        return outcome switch
        {
            DeletionConfirmOutcome.Confirmed => Page("Account deletion scheduled",
                "<p>Your account will be deleted in 7 days. Open the Balsm app to cancel before then.</p>",
                StatusCodes.Status200OK),
            DeletionConfirmOutcome.Expired => Page("This link has expired",
                "<p>Request account deletion again from the Balsm app to get a new link.</p>",
                StatusCodes.Status410Gone),
            _ => Page("This link is not valid",
                "<p>It may have been used already. Request account deletion again from the Balsm app if needed.</p>",
                StatusCodes.Status410Gone),
        };
    }

    private ContentResult Page(string title, string body, int status) => new()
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

    [HttpPost("cancel")]
    public async Task<IActionResult> Cancel(CancellationToken ct)
    {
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

    /// <summary>Deletes the caller's account now, skipping the grace period.</summary>
    /// <remarks>
    /// Dev/staging only: offered when <c>Deletion:AllowImmediate</c> is true
    /// (default false; never set in production), otherwise 404. Requires an
    /// authenticated user; acts only on the caller's own account. Runs the same
    /// per-account erasure as the nightly purge; a failed Apple revoke is
    /// recorded as failed_final and does not block the deletion.
    /// </remarks>
    /// <response code="204">The account is erased.</response>
    /// <response code="401">No valid access token.</response>
    /// <response code="404">This server does not offer immediate deletion.</response>
    /// <response code="500">The account's auth data could not be erased; the account was kept.</response>
    [HttpPost("immediate")]
    [EndpointName("Deletion_Immediate")]
    [EndpointSummary("Delete the caller's account immediately (dev/staging only)")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> Immediate(CancellationToken ct)
    {
        if (!configuration.GetValue("Deletion:AllowImmediate", false))
            return Problem(statusCode: StatusCodes.Status404NotFound, title: "Immediate deletion is not offered by this server");

        var purged = await mediator.Send(new DeleteAccountImmediatelyCommand(CurrentUserId), ct);
        return purged
            ? NoContent()
            : Problem(statusCode: StatusCodes.Status500InternalServerError, title: "The account could not be erased");
    }
}

/// <param name="CountryCode">Accepted for older clients and ignored when the account has a country.</param>
public sealed record IntakeRequest(string? CountryCode = null, string? ReasonCode = null);
