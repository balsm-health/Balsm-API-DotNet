using Balsm.SharedKernel.Results;

namespace Balsm.Auth.Domain;

/// <summary>Expected-failure catalog for the Auth context (Result pattern).</summary>
public static class AuthErrors
{
    /// <summary>Uniform credential failure — never reveals whether the
    /// account exists or the password is wrong.</summary>
    public static readonly Error InvalidCredentials =
        new("Auth.InvalidCredentials", "Invalid email or password.");

    /// <summary>The message sent with a 423 AccountLocked: too many failed
    /// attempts for an address, unknown addresses included.</summary>
    public static string LockedMessage(int seconds) => $"Too many attempts. Try again in {seconds} seconds.";

    /// <summary>The Apple/Google account already belongs to another Balsm account.</summary>
    public static readonly Error IdentityInUse =
        new("IdentityInUse", "This sign-in account is already connected to another Balsm account.");

    /// <summary>The user already has a different account of this provider connected.</summary>
    public static readonly Error ProviderAlreadyLinked =
        new("ProviderAlreadyLinked", "A different account of this provider is already connected.");

    /// <summary>Removing the identity would leave the user no way to sign in.</summary>
    public static readonly Error LastSignInMethod =
        new("LastSignInMethod", "The last sign-in method cannot be disconnected.");

    /// <summary>The user has no identity of that provider.</summary>
    public static readonly Error IdentityNotLinked =
        new("IdentityNotLinked", "No such sign-in method is connected.");

    /// <summary>The mailbox (by <see cref="ValueObjects.EmailCanonical"/>) already
    /// signs in to another Balsm account.</summary>
    public static readonly Error EmailInUse =
        new("EmailInUse", "This email already belongs to another Balsm account.");

    /// <summary>The address is not a usable email address.</summary>
    public static readonly Error InvalidEmail =
        new("InvalidEmail", "Enter a valid email address.");

    /// <summary>The emailed code is wrong, expired, already used, or out of tries.</summary>
    public static readonly Error InvalidCode =
        new("InvalidCode", "The code is wrong or has expired.");

    /// <summary>The password does not meet <see cref="PasswordPolicy"/>.</summary>
    public static readonly Error WeakPassword =
        new("WeakPassword", "Password must be at least 8 characters.");

    /// <summary>Changing an existing password needs the current one, and the request had none.</summary>
    public static readonly Error CurrentPasswordRequired =
        new("CurrentPasswordRequired", "Enter your current password to change it.");

    /// <summary>The current password given with a password change is wrong. Counts towards the sign-in lockout.</summary>
    public static readonly Error CurrentPasswordInvalid =
        new("CurrentPasswordInvalid", "The current password is wrong.");

    /// <summary>The link ticket is unknown, used, or past its ten minutes: sign in
    /// with the provider again to start over.</summary>
    public static readonly Error LinkExpired =
        new("LinkExpired", "This step has expired. Sign in again to start over.");

    /// <summary>The Apple/Google ID token failed validation (signature, audience,
    /// expiry or Apple nonce) on a link request.</summary>
    public static readonly Error InvalidProviderToken =
        new("InvalidProviderToken", "The sign-in token could not be verified.");
}
