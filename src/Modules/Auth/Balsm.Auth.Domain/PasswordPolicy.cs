namespace Balsm.Auth.Domain;

/// <summary>The one password rule every path that sets a password applies:
/// setting, resetting and adding email + password to an account.</summary>
public static class PasswordPolicy
{
    public const int MinLength = 8;

    public static bool IsAcceptable(string? password) => password is not null && password.Length >= MinLength;
}
