using System.Security.Cryptography;
using System.Text;

namespace Balsm.Deletion.Domain.Entities;

/// <summary>
/// A pending account-deletion request awaiting confirmation from an emailed
/// single-use link (production, <c>Deletion:ConfirmByEmail</c>). Only the
/// SHA-256 hash of the link token is stored; one active row per account.
/// </summary>
public sealed class DeletionConfirmation
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid UserId { get; private set; }
    public string TokenHash { get; private set; } = string.Empty;
    public DateTime CreatedAt { get; private set; }
    public DateTime ExpiresAt { get; private set; }
    public DateTime? UsedAt { get; private set; }

    /// <summary>Language of the emails for this request (<c>en</c> or <c>ar</c>), so a resend matches.</summary>
    public string Language { get; private set; } = "en";

    private DeletionConfirmation() { }

    /// <summary>Creates a confirmation and returns it with the raw token (to email, never store).</summary>
    public static (DeletionConfirmation Confirmation, string Token) Create(Guid userId, DateTime now, string language = "en")
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (new DeletionConfirmation
        {
            UserId = userId,
            TokenHash = HashToken(token),
            CreatedAt = now,
            ExpiresAt = now + Lifetime,
            Language = NormalizeLanguage(language),
        }, token);
    }

    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary><c>ar</c> for any Arabic tag (e.g. <c>ar-EG</c>), otherwise <c>en</c>.</summary>
    public static string NormalizeLanguage(string? language) =>
        language?.Trim().StartsWith("ar", StringComparison.OrdinalIgnoreCase) == true ? "ar" : "en";

    public bool IsExpired(DateTime now) => ExpiresAt <= now;

    public void MarkUsed(DateTime now) => UsedAt = now;
}
