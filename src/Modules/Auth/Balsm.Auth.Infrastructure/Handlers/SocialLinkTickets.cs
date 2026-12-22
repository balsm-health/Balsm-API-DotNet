using Balsm.Auth.Application.Commands;
using Balsm.Auth.Domain.Entities;
using Balsm.Auth.Domain.ValueObjects;
using Balsm.Auth.Infrastructure.Data;
using Balsm.Infrastructure.Auth;
using Microsoft.EntityFrameworkCore;

namespace Balsm.Auth.Infrastructure.Handlers;

/// <summary>
/// Holds back a first Apple/Google sign-in that may belong to an existing
/// account (see <see cref="SocialLinkTicket"/>), and reads tickets back.
/// </summary>
internal static class SocialLinkTickets
{
    private const string AppleRelayDomain = "@privaterelay.appleid.com";

    /// <summary>True when Apple hid the address or sent none: no account can match it.</summary>
    public static bool IsHiddenAppleEmail(string? email, bool isPrivateEmail) =>
        email is null || isPrivateEmail || email.EndsWith(AppleRelayDomain, StringComparison.OrdinalIgnoreCase);

    /// <summary>The email identity that signs in with <paramref name="email"/>'s mailbox, if any.</summary>
    public static Task<UserIdentity?> FindEmailIdentityAsync(AuthDbContext db, string email, CancellationToken ct)
    {
        var canonical = EmailCanonical.From(email);
        return db.UserIdentities.AsNoTracking()
            .FirstOrDefaultAsync(i => i.Provider == UserIdentity.EmailProvider && i.EmailCanonical == canonical, ct);
    }

    /// <summary>
    /// Saves a ticket for the held-back sign-in and builds the offer the app
    /// shows. With <paramref name="target"/> (the email identity the provider's
    /// verified address matched) the offer describes that account; without it
    /// the reason is <see cref="AccountLinkReasons.HiddenEmail"/>. Also sweeps
    /// tickets that expired more than a day ago.
    /// </summary>
    public static async Task<AccountLinkOffer> HoldAsync(
        AuthDbContext db, OtpService otp, SocialSignUpRequest signIn, UserIdentity? target, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        await db.SocialLinkTickets.Where(t => t.ExpiresAt < now.AddDays(-1)).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        var (token, tokenHash) = otp.GenerateToken();
        var ticket = SocialLinkTicket.Create(
            tokenHash, signIn.Provider, signIn.Subject, signIn.Email, signIn.EmailVerified, signIn.CountryCode,
            signIn.GivenName, signIn.FamilyName, signIn.AppleRefreshTokenCiphertext, hiddenEmail: target is null, now);
        if (target is not null) ticket.Target(target.UserId, target.EmailNormalized!);
        db.SocialLinkTickets.Add(ticket);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var seconds = (int)SocialLinkTicket.Lifetime.TotalSeconds;
        if (target is null)
            return new AccountLinkOffer(token, AccountLinkReasons.HiddenEmail, signIn.Provider,
                null, null, [], false, false, null, seconds);

        var identities = await db.UserIdentities.AsNoTracking()
            .Where(i => i.UserId == target.UserId)
            .ToListAsync(ct).ConfigureAwait(false);
        var sameProvider = identities.FirstOrDefault(i => i.Provider == signIn.Provider);
        return new AccountLinkOffer(
            token,
            AccountLinkReasons.EmailMatch,
            signIn.Provider,
            target.EmailNormalized,
            identities.Min(i => i.CreatedAt).ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture),
            identities.OrderBy(i => i.Provider == UserIdentity.EmailProvider ? 0 : 1).ThenBy(i => i.CreatedAt)
                .Select(i => i.Provider).Distinct().ToList(),
            target.HasPassword,
            sameProvider is not null,
            Mask(sameProvider?.EmailNormalized),
            seconds);
    }

    /// <summary>The live ticket for <paramref name="token"/>, tracked; null when unknown, used or expired.</summary>
    public static async Task<SocialLinkTicket?> FindLiveAsync(AuthDbContext db, OtpService otp, string token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var hash = otp.HashToken(token);
        var ticket = await db.SocialLinkTickets.FirstOrDefaultAsync(t => t.TokenHash == hash, ct).ConfigureAwait(false);
        return ticket is not null && ticket.IsLive(DateTime.UtcNow) ? ticket : null;
    }

    /// <summary>
    /// Until when linking to <paramref name="userId"/> is paused: its tickets
    /// spent <see cref="SocialLinkTicket.MaxCodeAttempts"/> tries within
    /// <see cref="SocialLinkTicket.PauseAfterFailures"/>. Null when not paused.
    /// </summary>
    public static async Task<DateTime?> PausedUntilAsync(AuthDbContext db, Guid userId, CancellationToken ct)
    {
        var since = DateTime.UtcNow - SocialLinkTicket.PauseAfterFailures;
        var recent = await db.SocialLinkTickets.AsNoTracking()
            .Where(t => t.TargetUserId == userId && t.LastAttemptAt > since && t.ConsumedAt == null)
            .Select(t => new { t.Attempts, t.LastAttemptAt })
            .ToListAsync(ct).ConfigureAwait(false);
        if (recent.Sum(t => t.Attempts) < SocialLinkTicket.MaxCodeAttempts) return null;
        return recent.Max(t => t.LastAttemptAt)!.Value + SocialLinkTicket.PauseAfterFailures;
    }

    /// <summary>
    /// <c>la•••8@gmail.com</c>: enough for the owner to recognise their other
    /// account, not enough to read it out.
    /// </summary>
    public static string? Mask(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var at = email.IndexOf('@');
        if (at <= 0) return "•••";
        var local = email[..at];
        var shown = local.Length <= 2 ? local[..1] : local[..2];
        var tail = local.Length > 3 ? local[^1..] : string.Empty;
        return $"{shown}•••{tail}{email[at..]}";
    }
}
