using System.Net;
using Balsm.Auth.Domain.Entities;
using Balsm.Infrastructure.Audit;
using FluentAssertions;
using Xunit;

namespace Balsm.API.IntegrationTests;

/// <summary>
/// Every change to how an account signs in leaves a platform audit-log entry
/// naming the account, action, provider and outcome, never an address, code,
/// ticket or provider subject.
/// </summary>
public sealed partial class AuthSocialLinkEndpointTests
{
    [Fact]
    public async Task PostGoogle_GmailAutoLinked_AuditsAutoLink()
    {
        var audit = new RecordingAuditLogWriter();
        using var host = Host(new CapturingLinkMailer(), audit: audit);
        var local = Unique("gma").Replace("-", "");
        var email = $"{local}@gmail.com";
        var userId = await SeedAccountAsync(host, email);
        var sub = Unique("g");

        (await GoogleAsync(host, sub, email)).StatusCode.Should().Be(HttpStatusCode.OK);

        audit.ShouldHaveOnly(userId, "SocialLink.AutoLinked", "google", "success", email, sub);
    }

    [Fact]
    public async Task Verify_CorrectCode_AuditsLinkedByCode()
    {
        var mailer = new CapturingLinkMailer();
        var audit = new RecordingAuditLogWriter();
        using var host = Host(mailer, audit: audit);
        var email = $"{Unique("aud-code")}@example.test";
        var userId = await SeedAccountAsync(host, email);
        var sub = Unique("g");
        var ticket = (await LinkOfferAsync(await GoogleAsync(host, sub, email))).GetProperty("ticket").GetString()!;
        await CodeAsync(host, ticket);

        (await VerifyAsync(host, ticket, mailer.Codes[0].Code)).StatusCode.Should().Be(HttpStatusCode.OK);

        audit.ShouldHaveOnly(userId, "SocialLink.LinkedByCode", "google", "success", email, sub, ticket, mailer.Codes[0].Code);
    }

    [Fact]
    public async Task Verify_AccountHadAnotherGoogle_AuditsReplacement()
    {
        var mailer = new CapturingLinkMailer();
        var audit = new RecordingAuditLogWriter();
        using var host = Host(mailer, audit: audit);
        var email = $"{Unique("aud-repl")}@example.test";
        var userId = await SeedAccountAsync(host, email, UserIdentity.Create(Guid.Empty, "google", Unique("g-old"), "old.one@gmail.com"));
        var sub = Unique("g");
        var ticket = (await LinkOfferAsync(await GoogleAsync(host, sub, email))).GetProperty("ticket").GetString()!;
        await CodeAsync(host, ticket);

        (await VerifyAsync(host, ticket, mailer.Codes[0].Code)).StatusCode.Should().Be(HttpStatusCode.OK);

        audit.ShouldHaveOnly(userId, "SocialLink.ProviderReplaced", "google", "success", email, sub, "old.one@gmail.com");
    }

    [Fact]
    public async Task Separate_AuditsTheNewAccount()
    {
        var audit = new RecordingAuditLogWriter();
        using var host = Host(new CapturingLinkMailer(), audit: audit);
        var email = $"{Unique("aud-sep")}@example.test";
        await SeedAccountAsync(host, email);
        var sub = Unique("g");
        var ticket = (await LinkOfferAsync(await GoogleAsync(host, sub, email))).GetProperty("ticket").GetString()!;

        var separate = await SeparateAsync(host, ticket);

        var newId = (await DataAsync(separate)).GetProperty("user_id").GetGuid();
        audit.ShouldHaveOnly(newId, "SocialLink.SeparateAccountCreated", "google", "success", email, sub, ticket);
    }

    [Fact]
    public async Task Verify_LastWrongCode_AuditsPauseOnce()
    {
        var mailer = new CapturingLinkMailer();
        var audit = new RecordingAuditLogWriter();
        using var host = Host(mailer, audit: audit);
        var email = $"{Unique("aud-pause")}@example.test";
        var userId = await SeedAccountAsync(host, email);
        var sub = Unique("g");
        var ticket = (await LinkOfferAsync(await GoogleAsync(host, sub, email))).GetProperty("ticket").GetString()!;
        await CodeAsync(host, ticket);
        var wrong = WrongCode(mailer.Codes[0].Code);

        foreach (var _ in Enumerable.Range(0, 4)) await VerifyAsync(host, ticket, wrong);

        audit.ShouldHaveOnly(userId, "SocialLink.Paused", "google", "denied", email, sub, ticket, wrong);
    }
}

/// <summary>Keeps audit rows instead of writing them to the platform database.</summary>
public sealed class RecordingAuditLogWriter : IAuditLogWriter
{
    public List<AuditLog> Rows { get; } = [];

    public Task WriteAsync(AuditLog row, CancellationToken ct = default)
    {
        lock (Rows) Rows.Add(row);
        return Task.CompletedTask;
    }

    /// <summary>Exactly one Auth row, for <paramref name="userId"/>, carrying none of <paramref name="secrets"/>.</summary>
    public void ShouldHaveOnly(Guid userId, string action, string provider, string outcome, params string[] secrets)
    {
        var row = Rows.Where(r => r.Module == "Auth").Should().ContainSingle().Subject;
        row.Action.Should().Be(action);
        row.TargetType.Should().Be("User");
        row.TargetId.Should().Be(userId.ToString());
        row.CorrelationId.Should().NotBeNullOrEmpty();
        row.DetailsJson.Should().Be($$"""{"provider":"{{provider}}","outcome":"{{outcome}}"}""");
        var written = string.Join('|', row.Actor, row.TargetId, row.DetailsJson, row.CorrelationId);
        foreach (var secret in secrets) written.Should().NotContain(secret);
    }
}
