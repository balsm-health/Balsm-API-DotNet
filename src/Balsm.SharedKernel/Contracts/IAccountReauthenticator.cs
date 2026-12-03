namespace Balsm.SharedKernel.Contracts;

/// <summary>
/// Proof of a recent sign-in, sent with a sensitive request (account deletion).
/// Never logged: it carries a password or an ID token.
/// </summary>
/// <param name="Method"><c>password</c>, <c>apple</c>, <c>google</c> or <c>email_code</c> (see <see cref="ReauthMethods"/>).</param>
/// <param name="Password">For <c>password</c>.</param>
/// <param name="IdToken">For <c>apple</c> and <c>google</c>: a fresh ID token from the provider.</param>
/// <param name="Nonce">For <c>apple</c>: the raw nonce whose SHA-256 hex is the token's <c>nonce</c> claim.</param>
/// <param name="Code">For <c>email_code</c>: the six-digit code emailed by <see cref="IAccountReauthenticator.SendEmailCodeAsync"/>.</param>
public sealed record ReauthProof(
    string? Method, string? Password = null, string? IdToken = null, string? Nonce = null, string? Code = null)
{
    // Records print every member; this one must never reach a log line.
    public override string ToString() => $"ReauthProof {{ Method = {Method} }}";
}

public enum ReauthOutcome
{
    /// <summary>The account has no sign-in identity at all (device-only).</summary>
    NotRequired,

    /// <summary>The proof matches one of the account's own identities.</summary>
    Verified,

    /// <summary>The account must re-authenticate and sent no proof.</summary>
    Required,

    /// <summary>A proof was sent and did not verify, or names a method the account does not have.</summary>
    Failed,
}

/// <summary>The re-authentication methods, as named on the wire.</summary>
public static class ReauthMethods
{
    public const string Password = "password";
    public const string Apple = "apple";
    public const string Google = "google";
    public const string EmailCode = "email_code";
}

/// <summary>Where a re-authentication code went.</summary>
/// <param name="SentTo">The full address; callers mask it before it leaves the server. Never logged.</param>
/// <param name="ExpiresInSeconds">How long the code lives.</param>
public sealed record ReauthCodeDelivery(string SentTo, int ExpiresInSeconds)
{
    public override string ToString() => $"ReauthCodeDelivery {{ ExpiresInSeconds = {ExpiresInSeconds} }}";
}

/// <summary>
/// Checks a re-authentication proof against the account's own sign-in
/// identities. Implemented by the Auth module.
/// </summary>
public interface IAccountReauthenticator
{
    Task<ReauthOutcome> VerifyAsync(Guid userId, ReauthProof? proof, CancellationToken ct = default);

    /// <summary>
    /// The methods this account can re-authenticate with, in a fixed order
    /// (<c>password</c>, <c>apple</c>, <c>google</c>, <c>email_code</c>); empty for a
    /// device-only account, which needs none.
    /// </summary>
    Task<IReadOnlyList<string>> GetMethodsAsync(Guid userId, CancellationToken ct = default);

    /// <summary>
    /// Emails a single-use six-digit code to the account's address (its email
    /// identity, else an Apple/Google email snapshot) and drops any earlier
    /// one. Null when the account has no email on file.
    /// </summary>
    Task<ReauthCodeDelivery?> SendEmailCodeAsync(Guid userId, string? language, CancellationToken ct = default);
}
