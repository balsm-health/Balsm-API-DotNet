namespace Balsm.SharedKernel.Contracts;

/// <summary>
/// Resolves an account's email address for account-level notices (e.g. the
/// deletion confirmation link). Implemented by the Auth module.
/// </summary>
public interface IAccountEmailLookup
{
    /// <summary>The account's email, or null when none is stored.</summary>
    Task<string?> GetEmailAsync(Guid userId, CancellationToken ct = default);
}
