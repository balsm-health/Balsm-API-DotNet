namespace Balsm.Auth.Domain.Entities;

/// <summary>
/// A first Apple/Google sign-in held back because it may belong to an
/// existing Balsm account: its verified email already signs in to one, or
/// Apple hid the address (Hide My Email, or none sent) so nobody can tell.
/// The person chooses: link the provider to the existing account after a
/// code emailed to that account, or create a separate account. Nothing is
/// linked or created until then.
/// </summary>
/// <remarks>
/// Keyed by the HMAC hash of a random token the app holds; the raw token is
/// never stored. Lives ten minutes. Holds what the sign-in needs later (the
/// provider subject, the name Apple sends only once, Apple's encrypted
/// refresh token, the country), and drops the name and the Apple token when
/// it is redeemed.
/// </remarks>
public sealed class SocialLinkTicket
{
    /// <summary>Wrong codes one ticket allows before linking pauses.</summary>
    public const int MaxCodeAttempts = 3;

    /// <summary>Codes one ticket may send, the first included.</summary>
    public const int MaxCodesSent = 5;

    /// <summary>How long the person has to choose, from the sign-in.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>The shortest gap between two codes for one ticket.</summary>
    public static readonly TimeSpan ResendCooldown = TimeSpan.FromSeconds(30);

    /// <summary>How long linking to an account pauses after too many wrong codes.</summary>
    public static readonly TimeSpan PauseAfterFailures = TimeSpan.FromMinutes(15);

    private SocialLinkTicket() { }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public string TokenHash { get; private set; } = string.Empty;

    /// <summary><c>google</c> or <c>apple</c>.</summary>
    public string Provider { get; private set; } = string.Empty;
    public string ProviderSubject { get; private set; } = string.Empty;

    /// <summary>The address the provider sent (trimmed, lowercased), if any.</summary>
    public string? ProviderEmail { get; private set; }
    public bool ProviderEmailVerified { get; private set; }
    public string CountryCode { get; private set; } = string.Empty;
    public string? GivenName { get; private set; }
    public string? FamilyName { get; private set; }
    public byte[]? AppleRefreshTokenCiphertext { get; private set; }

    /// <summary>True when Apple hid the address, so the person names the account's
    /// email themselves; false when the provider's address matched an account.</summary>
    public bool HiddenEmail { get; private set; }

    /// <summary>The account the code goes to; null until one is known.</summary>
    public Guid? TargetUserId { get; private set; }

    /// <summary>Where the code is emailed: the target's email sign-in address.</summary>
    public string? TargetEmail { get; private set; }

    /// <summary>The app's language at the last code request; the linked notice uses it too.</summary>
    public string? Language { get; private set; }
    public string? CodeHash { get; private set; }
    public DateTime? CodeSentAt { get; private set; }
    public int CodesSent { get; private set; }

    /// <summary>Codes compared against this ticket, all codes together. Raised in
    /// the database before each comparison so parallel guesses cannot share a try.</summary>
    public int Attempts { get; private set; }

    /// <summary>When a code was last compared. Linking to an account pauses for
    /// <see cref="PauseAfterFailures"/> once its tickets spend <see cref="MaxCodeAttempts"/>
    /// tries within that time, so a fresh sign-in does not buy fresh tries.</summary>
    public DateTime? LastAttemptAt { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime ExpiresAt { get; private set; }
    public DateTime? ConsumedAt { get; private set; }

    public static SocialLinkTicket Create(
        string tokenHash, string provider, string providerSubject, string? providerEmail, bool providerEmailVerified,
        string countryCode, string? givenName, string? familyName, byte[]? appleRefreshTokenCiphertext, bool hiddenEmail,
        DateTime now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerSubject);
        return new SocialLinkTicket
        {
            TokenHash = tokenHash,
            Provider = provider,
            ProviderSubject = providerSubject,
            ProviderEmail = string.IsNullOrWhiteSpace(providerEmail) ? null : providerEmail.Trim().ToLowerInvariant(),
            ProviderEmailVerified = providerEmailVerified,
            CountryCode = countryCode,
            GivenName = givenName,
            FamilyName = familyName,
            AppleRefreshTokenCiphertext = appleRefreshTokenCiphertext,
            HiddenEmail = hiddenEmail,
            CreatedAt = now,
            ExpiresAt = now + Lifetime,
        };
    }

    /// <summary>Unredeemed and not past <see cref="ExpiresAt"/>.</summary>
    public bool IsLive(DateTime now) => ConsumedAt is null && ExpiresAt > now;

    /// <summary>When the next code may be sent, or null when one may go now.</summary>
    public DateTime? NextCodeAt(DateTime now) =>
        CodeSentAt is { } sent && sent + ResendCooldown > now ? sent + ResendCooldown : null;

    /// <summary>Points the ticket at an account. A different account drops the
    /// code already sent: it was for another mailbox.</summary>
    public void Target(Guid userId, string email)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        if (TargetUserId != userId) CodeHash = null;
        TargetUserId = userId;
        TargetEmail = email;
    }

    /// <summary>Forgets the account, after the person named an address that has none.</summary>
    public void ClearTarget()
    {
        TargetUserId = null;
        TargetEmail = null;
        CodeHash = null;
    }

    /// <summary>Counts a code request. <paramref name="codeHash"/> is null when no
    /// code went out (the address has no account), so the request still costs a send.</summary>
    public void RecordCode(string? codeHash, string? language, DateTime now)
    {
        CodeHash = codeHash;
        CodeSentAt = now;
        CodesSent++;
        Language = language;
    }

    /// <summary>Marks the ticket used and drops the name and the Apple token,
    /// which now live on the account, or are not needed.</summary>
    public void Consume(DateTime now)
    {
        ConsumedAt = now;
        GivenName = null;
        FamilyName = null;
        AppleRefreshTokenCiphertext = null;
    }
}
