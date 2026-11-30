using System.ComponentModel;
using System.Security.Claims;
using Balsm.Auth.Application.Commands;
using Balsm.Auth.Domain;
using Balsm.SharedKernel.Results;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Balsm.Auth.Api.Controllers;

/// <summary>
/// The signed-in user's sign-in methods: list them, connect Apple or Google,
/// disconnect one. Linking is by provider <c>sub</c>, never email, and never
/// merges accounts. Linking creates no account, so it works whether or not
/// <c>SocialSignIn:Enabled</c> is on.
/// </summary>
[ApiController]
[Route("account/identities")]
[Authorize]
[Produces("application/json")]
public sealed class AccountIdentitiesController(IMediator mediator) : ControllerBase
{
    /// <summary>Lists the signed-in user's sign-in methods.</summary>
    /// <remarks>Requires an authenticated Balsm user (Bearer access token).</remarks>
    [HttpGet]
    [ProducesResponseType<AccountIdentitiesResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [EndpointSummary("List sign-in methods")]
    [EndpointDescription("Returns the email, Apple and Google identities on the signed-in account, with whether each can be disconnected.")]
    [EndpointName("Auth_ListAccountIdentities")]
    [Tags("Auth/AccountIdentities")]
    public async Task<IActionResult> List(CancellationToken ct) =>
        Ok(Wrap(await mediator.Send(new ListAccountIdentitiesQuery(CurrentUserId()), ct)));

    /// <summary>Connects a Google account to the signed-in user.</summary>
    /// <remarks>Requires an authenticated Balsm user. The ID token's audience must be <c>Google:ClientId</c>.
    /// Connecting the same Google account again is a no-op.</remarks>
    [HttpPost("google")]
    [Consumes("application/json")]
    [SocialSignInRateLimit]
    [ProducesResponseType<AccountIdentitiesResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)] // id_token missing
    [ProducesResponseType(StatusCodes.Status401Unauthorized)] // not signed in
    [ProducesResponseType<IdentityErrorResponse>(StatusCodes.Status422UnprocessableEntity)] // InvalidProviderToken
    [ProducesResponseType(StatusCodes.Status404NotFound)] // Google not configured
    [ProducesResponseType<IdentityErrorResponse>(StatusCodes.Status409Conflict)] // IdentityInUse, ProviderAlreadyLinked
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)] // RateLimitExceeded, Retry-After header
    [EndpointSummary("Connect Google")]
    [EndpointDescription("Links the Google account in the ID token to the signed-in user. 409 IdentityInUse when it belongs to another Balsm account; 409 ProviderAlreadyLinked when a different Google account is already connected; 422 InvalidProviderToken when the ID token fails validation.")]
    [EndpointName("Auth_LinkGoogleIdentity")]
    [Tags("Auth/AccountIdentities")]
    public async Task<IActionResult> LinkGoogle([FromBody] LinkGoogleIdentityRequest req, CancellationToken ct)
    {
        try
        {
            return ToResponse(await mediator.Send(new LinkGoogleIdentityCommand(CurrentUserId(), req.IdToken), ct));
        }
        catch (SocialSignInUnavailableException)
        {
            return NotFound();
        }
    }

    /// <summary>Connects an Apple account to the signed-in user.</summary>
    /// <remarks>Requires an authenticated Balsm user. The ID token is checked like sign-in
    /// (RS256, audience, nonce); the authorization code is exchanged for a refresh token kept
    /// (encrypted) so the grant can be revoked later.</remarks>
    [HttpPost("apple")]
    [Consumes("application/json")]
    [SocialSignInRateLimit]
    [ProducesResponseType<AccountIdentitiesResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)] // id_token missing
    [ProducesResponseType(StatusCodes.Status401Unauthorized)] // not signed in
    [ProducesResponseType<IdentityErrorResponse>(StatusCodes.Status422UnprocessableEntity)] // InvalidProviderToken: invalid ID token, missing or mismatched nonce
    [ProducesResponseType(StatusCodes.Status404NotFound)] // Apple not configured
    [ProducesResponseType<IdentityErrorResponse>(StatusCodes.Status409Conflict)] // IdentityInUse, ProviderAlreadyLinked
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)] // RateLimitExceeded, Retry-After header
    [EndpointSummary("Connect Apple")]
    [EndpointDescription("Links the Apple account in the ID token to the signed-in user. Same conflicts as Connect Google; 422 InvalidProviderToken for an invalid ID token or nonce.")]
    [EndpointName("Auth_LinkAppleIdentity")]
    [Tags("Auth/AccountIdentities")]
    public async Task<IActionResult> LinkApple([FromBody] LinkAppleIdentityRequest req, CancellationToken ct)
    {
        try
        {
            return ToResponse(await mediator.Send(
                new LinkAppleIdentityCommand(CurrentUserId(), req.IdToken, req.AuthorizationCode, req.Nonce), ct));
        }
        catch (SocialSignInUnavailableException)
        {
            return NotFound();
        }
    }

    /// <summary>Disconnects Apple or Google from the signed-in user.</summary>
    /// <remarks>Requires an authenticated Balsm user. Disconnecting Apple revokes the stored
    /// Apple grant (best effort) first. The last sign-in method cannot be disconnected.</remarks>
    /// <param name="provider"><c>apple</c> or <c>google</c>.</param>
    /// <param name="ct">Request cancellation.</param>
    [HttpDelete("{provider}")]
    [ProducesResponseType<AccountIdentitiesResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<IdentityErrorResponse>(StatusCodes.Status404NotFound)] // IdentityNotLinked
    [ProducesResponseType<IdentityErrorResponse>(StatusCodes.Status409Conflict)] // LastSignInMethod
    [EndpointSummary("Disconnect Apple or Google")]
    [EndpointDescription("Removes the user's Apple or Google identity. 404 when not connected; 409 LastSignInMethod when it is the only way left to sign in.")]
    [EndpointName("Auth_UnlinkIdentity")]
    [Tags("Auth/AccountIdentities")]
    public async Task<IActionResult> Unlink([FromRoute] string provider, CancellationToken ct) =>
        ToResponse(await mediator.Send(new UnlinkIdentityCommand(CurrentUserId(), provider), ct));

    private Guid CurrentUserId() => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? User.FindFirstValue("sub") ?? Guid.Empty.ToString());

    private IActionResult ToResponse(Result<IReadOnlyList<AccountIdentityDto>> result)
    {
        if (result.IsSuccess) return Ok(Wrap(result.Value!));
        var body = new IdentityErrorResponse(new IdentityError(result.Error!.Code, result.Error.Message));
        if (result.Error == AuthErrors.IdentityNotLinked) return NotFound(body);
        // 422, not 401: a 401 on this authenticated route would make the app
        // refresh its own session and replay the request.
        if (result.Error == AuthErrors.InvalidProviderToken) return UnprocessableEntity(body);
        return Conflict(body);
    }

    private static AccountIdentitiesResponse Wrap(IReadOnlyList<AccountIdentityDto> identities) =>
        new(new AccountIdentitiesData(identities));
}

/// <summary>Body of <c>POST /account/identities/google</c>.</summary>
/// <param name="IdToken">Google ID token from the app's Google sign-in.</param>
public sealed record LinkGoogleIdentityRequest(
    [property: Description("Google ID token")] string IdToken);

/// <summary>Body of <c>POST /account/identities/apple</c>.</summary>
/// <param name="IdToken">Apple identity token.</param>
/// <param name="AuthorizationCode">Apple's one-time authorization code.</param>
/// <param name="Nonce">The raw nonce whose SHA-256 hex the app gave Apple.</param>
public sealed record LinkAppleIdentityRequest(
    [property: Description("Apple identity token")] string IdToken,
    [property: Description("Apple authorization code")] string? AuthorizationCode,
    [property: Description("Raw nonce; SHA-256 hex must match the token's nonce")] string? Nonce);

/// <summary>Sign-in methods envelope: <c>{"data":{"identities":[…]}}</c>.</summary>
public sealed record AccountIdentitiesResponse(AccountIdentitiesData Data);

/// <summary>The user's sign-in methods.</summary>
public sealed record AccountIdentitiesData(IReadOnlyList<AccountIdentityDto> Identities);

/// <summary>Error envelope: <c>{"error":{"code":"…","message":"…"}}</c>.</summary>
public sealed record IdentityErrorResponse(IdentityError Error);

/// <summary>An expected failure. Codes: <c>IdentityInUse</c>, <c>ProviderAlreadyLinked</c>,
/// <c>LastSignInMethod</c>, <c>IdentityNotLinked</c>, <c>InvalidProviderToken</c>.</summary>
public sealed record IdentityError(string Code, string Message);
