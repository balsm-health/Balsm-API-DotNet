using System.Text.Json.Nodes;
using Balsm.Infrastructure.OpenApi;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Balsm.API.OpenApi;

/// <summary>
/// Emits <c>x-balsm-breaking: true</c> (with <c>x-balsm-breaking-since</c> and
/// <c>x-balsm-breaking-note</c>) on every operation whose action carries
/// <see cref="BreakingChangeAttribute"/>; other operations are left alone.
/// </summary>
internal sealed class BreakingChangeOperationTransformer : IOpenApiOperationTransformer
{
    public const string Extension = "x-balsm-breaking";

    public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        var breaking = context.Description.ActionDescriptor.EndpointMetadata.OfType<BreakingChangeAttribute>().FirstOrDefault();
        if (breaking is null) return Task.CompletedTask;

        operation.Extensions ??= new Dictionary<string, IOpenApiExtension>();
        operation.Extensions[Extension] = new JsonNodeExtension(JsonValue.Create(true));
        operation.Extensions[$"{Extension}-since"] = new JsonNodeExtension(JsonValue.Create(breaking.Since));
        operation.Extensions[$"{Extension}-note"] = new JsonNodeExtension(JsonValue.Create(breaking.Note));
        return Task.CompletedTask;
    }
}
