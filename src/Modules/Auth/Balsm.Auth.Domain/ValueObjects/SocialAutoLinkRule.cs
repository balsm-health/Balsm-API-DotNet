namespace Balsm.Auth.Domain.ValueObjects;

/// <summary>
/// When a first Apple/Google sign-in whose address already signs in to an
/// account is linked to that account at once, without the emailed code.
/// The third condition, that the account has no other identity of the same
/// provider, is checked under the account's identity lock when linking.
/// </summary>
public static class SocialAutoLinkRule
{
    /// <summary>
    /// True when the provider verified <paramref name="email"/>, it is not an
    /// Apple private relay address, and either the provider runs the mailbox
    /// (<paramref name="providerManagesMailbox"/>: Gmail, or the address's own
    /// Google Workspace) or its domain is a <see cref="ConsumerEmailDomains"/> one.
    /// </summary>
    public static bool Allows(string? email, bool emailVerified, bool isPrivateRelay, bool providerManagesMailbox) =>
        emailVerified
        && !string.IsNullOrWhiteSpace(email)
        && !isPrivateRelay
        && (providerManagesMailbox || ConsumerEmailDomains.Contains(email));
}
