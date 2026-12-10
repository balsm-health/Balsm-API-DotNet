namespace Balsm.Infrastructure.OpenApi;

/// <summary>
/// Marks an action whose contract changed in a way existing clients can break on
/// (CLAUDE.md, OpenAPI per-change checklist). The generated operation carries
/// <c>"x-balsm-breaking": true</c> plus <c>x-balsm-breaking-since</c> and
/// <c>x-balsm-breaking-note</c>; the migration note itself lives in
/// <c>docs/api/openapi/CHANGELOG.md</c> under the same date.
/// </summary>
/// <param name="since">The changelog entry's date, <c>yyyy-MM-dd</c>.</param>
/// <param name="note">One line saying what changed for clients.</param>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class BreakingChangeAttribute(string since, string note) : Attribute
{
    public string Since { get; } = since;
    public string Note { get; } = note;
}
