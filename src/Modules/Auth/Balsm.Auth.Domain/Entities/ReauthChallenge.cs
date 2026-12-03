namespace Balsm.Auth.Domain.Entities;

/// A code emailed to a signed-in account so it can re-authenticate before a
/// sensitive request (account deletion). Keyed on the account, not an address,
/// and kept apart from sign-in codes: it can never sign anyone in. Only the
/// HMAC hash of the code is stored.
public sealed class ReauthChallenge
{
    /// Tries one code allows, the right one included.
    public const int MaxAttempts = 5;

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid UserId { get; private set; }
    public string CodeHash { get; private set; } = string.Empty;
    public DateTime ExpiresAt { get; private set; }
    public DateTime CreatedAt { get; private set; } = DateTime.UtcNow;
    public DateTime? ConsumedAt { get; private set; }

    /// Raised in the database before each comparison, so parallel guesses
    /// cannot share a try.
    public int Attempts { get; private set; }

    private ReauthChallenge() { }

    public static ReauthChallenge Create(Guid userId, string codeHash, DateTime expiresAt) =>
        new() { UserId = userId, CodeHash = codeHash, ExpiresAt = expiresAt };

    /// True while unredeemed, unexpired and with tries left.
    public bool IsRedeemable => ConsumedAt is null && ExpiresAt > DateTime.UtcNow && Attempts < MaxAttempts;

    /// Marks the code used (or superseded) so it cannot be redeemed.
    public void Consume() => ConsumedAt = DateTime.UtcNow;
}
