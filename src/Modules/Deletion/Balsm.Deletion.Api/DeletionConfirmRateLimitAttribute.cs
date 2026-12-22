using Balsm.Infrastructure.RateLimit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

namespace Balsm.Deletion.Api;

/// <summary>Per-IP limit on the anonymous deletion-confirmation link endpoints.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class DeletionConfirmRateLimitAttribute : Attribute, IAsyncResourceFilter
{
    public const int Limit = 10;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var http = context.HttpContext;
        var store = http.RequestServices.GetRequiredService<IRateLimitStore>();
        var ip = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        var decision = await store
            .TryConsumeAsync($"deletion-confirm:ip:{ip}", Limit, Window, http.RequestAborted)
            .ConfigureAwait(false);

        if (!decision.Allowed)
        {
            http.Response.Headers.RetryAfter = decision.RetryAfterSeconds.ToString();
            context.Result = new ObjectResult(new { error = new { code = "RateLimitExceeded" } }) // sync-ok: filter result, not Task.Result
            {
                StatusCode = StatusCodes.Status429TooManyRequests,
            };
            return;
        }

        await next().ConfigureAwait(false);
    }
}
