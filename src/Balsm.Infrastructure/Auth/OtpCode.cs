using System.Text;

namespace Balsm.Infrastructure.Auth;

/// <summary>
/// Reads an emailed code the way a person enters it. The email shows the code
/// split in two ("482 913") so it is easy to read, and a code copied from it
/// keeps that gap (sometimes a no-break or thin space); a phone set to Arabic
/// may type Arabic-Indic digits. Each is the same six digits, so spaces and
/// dashes are dropped and those digits read as ASCII before any comparison.
/// </summary>
public static class OtpCode
{
    public static string Normalize(string? presented)
    {
        if (string.IsNullOrEmpty(presented)) return string.Empty;
        var sb = new StringBuilder(presented.Length);
        foreach (var ch in presented)
        {
            if (char.IsWhiteSpace(ch) || ch is '-' or '‐' or '‑' or '‒' or '–' or '​')
                continue;
            sb.Append(ch switch
            {
                >= '٠' and <= '٩' => (char)('0' + (ch - '٠')),
                >= '۰' and <= '۹' => (char)('0' + (ch - '۰')),
                _ => ch,
            });
        }
        return sb.ToString();
    }
}
