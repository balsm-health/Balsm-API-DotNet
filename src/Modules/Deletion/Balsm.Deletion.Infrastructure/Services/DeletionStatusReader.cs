using Balsm.Account.Domain.Entities;
using Balsm.Account.Infrastructure.Data;
using Balsm.Deletion.Application.Commands;
using Balsm.Deletion.Domain.Entities;
using Balsm.Deletion.Infrastructure.Data;
using Balsm.SharedKernel.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Balsm.Deletion.Infrastructure.Services;

/// <summary>
/// Where an account's deletion request stands. A link found expired is audited
/// (<c>expired</c>) and dropped, so it is reported once.
/// </summary>
public sealed class DeletionStatusReader(
    DeletionDbContext db, AccountDbContext accountDb, IAccountEmailLookup emails, TimeProvider time)
{
    public async Task<DeletionStatus> GetAsync(Guid userId, CancellationToken ct)
    {
        var account = await accountDb.UserAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == userId, ct);
        if (account?.DeletionState == DeletionState.DELETION_REQUESTED)
            return new DeletionStatus(DeletionStates.Scheduled, null, null, account.DeletionGraceUntil);

        var now = time.GetUtcNow().UtcDateTime;
        var pending = await db.DeletionConfirmations
            .Where(c => c.UserId == userId && c.UsedAt == null)
            .ToListAsync(ct);

        var expired = pending.Where(c => c.IsExpired(now)).ToList();
        if (expired.Count > 0)
        {
            db.DeletionConfirmations.RemoveRange(expired);
            db.DeletionAudits.Add(DeletionAudit.Record(userId, DeletionAudit.Events.Expired, now));
            await db.SaveChangesAsync(ct);
        }

        var live = pending.Except(expired).OrderByDescending(c => c.CreatedAt).FirstOrDefault();
        if (live is null) return DeletionStatus.None;

        var email = await emails.GetEmailAsync(userId, ct);
        return new DeletionStatus(DeletionStates.AwaitingEmailConfirmation,
            string.IsNullOrWhiteSpace(email) ? null : Mask(email), live.ExpiresAt, null);
    }

    /// <summary><c>mona@gmail.com</c> → <c>m***@g***.com</c>: first letters and the top-level domain only.</summary>
    public static string Mask(string email)
    {
        var at = email.IndexOf('@');
        if (at <= 0 || at == email.Length - 1) return "***";
        var local = email[..at];
        var domain = email[(at + 1)..];
        var dot = domain.LastIndexOf('.');
        var tld = dot > 0 && dot < domain.Length - 1 ? domain[dot..] : string.Empty;
        return $"{local[0]}***@{domain[0]}***{tld}";
    }
}

/// <summary>The emailed confirm and cancel URLs for one token.</summary>
public sealed record DeletionLinks(string Confirm, string Cancel)
{
    public static DeletionLinks For(Microsoft.Extensions.Configuration.IConfiguration configuration, string token)
    {
        var linkBase = (configuration["Otp:LinkBaseUrl"] ?? "http://localhost:5000").TrimEnd('/');
        var t = Uri.EscapeDataString(token);
        return new DeletionLinks($"{linkBase}/deletion/confirm?token={t}", $"{linkBase}/deletion/cancel?token={t}");
    }

    // The token is a credential: keep it out of anything that prints this record.
    public override string ToString() => "DeletionLinks { }";
}
