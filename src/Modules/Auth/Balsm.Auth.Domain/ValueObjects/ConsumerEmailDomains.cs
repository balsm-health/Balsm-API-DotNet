using System.Collections.Frozen;

namespace Balsm.Auth.Domain.ValueObjects;

/// <summary>
/// Mailbox providers that keep their domains for themselves: anyone can open an
/// address there, nobody can own the domain. A customer domain can lapse and be
/// registered again by someone else, who then receives the old owner's mail; an
/// address at one of these providers cannot outlive its owner that way, so a
/// provider-verified address here is trusted to mean the mailbox's owner (see
/// <see cref="SocialAutoLinkRule"/>).
/// </summary>
/// <remarks>
/// An explicit list, matched on the whole domain: no wildcard or suffix
/// matching, so <c>yahoo.co.uk</c> is in only because it is listed, and
/// <c>mail.gmail.com</c> or <c>gmail.com.evil.example</c> never are. Add a
/// country variant only when that provider issues addresses on it.
/// </remarks>
public static class ConsumerEmailDomains
{
    /// <summary>Every listed domain, lowercase.</summary>
    public static readonly FrozenSet<string> All = new[]
    {
        // Google
        "gmail.com", "googlemail.com",
        // Apple (iCloud Mail)
        "icloud.com", "me.com", "mac.com",
        // Microsoft (Outlook.com)
        "outlook.com", "hotmail.com", "live.com", "msn.com",
        "hotmail.co.uk", "hotmail.fr", "hotmail.de", "hotmail.it", "hotmail.es",
        "live.co.uk", "live.fr",
        // Yahoo
        "yahoo.com", "ymail.com", "yahoo.co.uk", "yahoo.fr", "yahoo.de",
        // AOL
        "aol.com",
        // Proton
        "proton.me", "protonmail.com",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True when <paramref name="email"/>'s domain, after
    /// <see cref="EmailCanonical"/>, is one of <see cref="All"/>. Case-insensitive;
    /// false for null, blank or an address without a domain.
    /// </summary>
    public static bool Contains(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;
        var canonical = EmailCanonical.From(email);
        var at = canonical.LastIndexOf('@');
        return at >= 0 && All.Contains(canonical[(at + 1)..]);
    }
}
