namespace Balsm.SharedKernel.Contracts;

/// <summary>
/// Proof of a recent sign-in, sent with a sensitive request (account deletion).
/// Never logged: it carries a password or an ID token.
/// </summary>
/// <param name="Method"><c>password</c>, <c>apple</c> or <c>google</c>.</param>
/// <param name="Password">For <c>password</c>.</param>
/// <param name="IdToken">For <c>apple</c> and <c>google</c>: a fresh ID token from the provider.</param>
/// <param name="Nonce">For <c>apple</c>: the raw nonce whose SHA-256 hex is the token's <c>nonce</c> claim.</param>
public sealed record ReauthProof(string? Method, string? Password = null, string? IdToken = null, string? Nonce = null)
{
    // Records print every member; this one must never reach a log line.
    public override string ToString() => $"ReauthProof {{ Method = {Method} }}";
}

public enum ReauthOutcome
{
    /// <summary>The account has no identity it could re-authenticate with (device-only).</summary>
    NotRequired,

    /// <summary>The proof matches one of the account's own identities.</summary>
    Verified,

    /// <summary>The account must re-authenticate and sent no proof.</summary>
    Required,

    /// <summary>A proof was sent and did not verify, or names a method the account does not have.</summary>
    Failed,
}

/// <summary>
/// Checks a re-authentication proof against the account's own sign-in
/// identities. Implemented by the Auth module.
/// </summary>
public interface IAccountReauthenticator
{
    Task<ReauthOutcome> VerifyAsync(Guid userId, ReauthProof? proof, CancellationToken ct = default);
}
