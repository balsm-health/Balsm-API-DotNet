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
        await mediator.Send(new IntakeDeletionCommand(CurrentUserId, req?.CountryCode, req?.ReasonCode), ct);
        return Ok(new { data = new { grace_until = DateTime.UtcNow.AddDays(7) } });
    }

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
