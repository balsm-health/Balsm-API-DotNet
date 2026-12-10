using System.Globalization;
using System.Net;

namespace Balsm.Infrastructure.Auth;

/// <summary>
/// The security notice sent to an account when an Apple or Google account was
/// linked to it at sign-in, or replaced a different one: what changed, from which
/// device and when, and how to undo it. Built from the branded layout in
/// <c>Templates/account-notice/{ar,en}.html</c> (the design system's
/// "account linked" email), in English or Arabic (right-to-left). No link and
/// no code: undoing happens in the app, signed in. Never any health data.
/// </summary>
public static class ProviderLinkedEmail
{
    private const string DeviceStart = "<!--DEVICE_START-->";
    private const string DeviceEnd = "<!--DEVICE_END-->";
    private const int MaxDeviceLength = 60;

    private sealed record Words(
        string LinkedTitle, string LinkedPreheader, string LinkedIntro,
        string ChangedTitle, string ChangedPreheader, string ChangedIntro,
        string Chip, string NotYouTitle, string NotYouBefore, string NotYouPath, string NotYouAfter, string NoHealth,
        string AmPm, string Utc);

    // {0} is the provider's name. NotYou* is one sentence with the menu path in bold.
    private static readonly Dictionary<string, Words> Copy = new()
    {
        ["en"] = new(
            LinkedTitle: "{0} was linked to your account",
            LinkedPreheader: "You can now sign in to Balsm with {0} or with your email.",
            LinkedIntro: "{0} sign-in is now linked to your Balsm.health account. You can now sign in with {0} or with your email.",
            ChangedTitle: "Your {0} sign-in changed",
            ChangedPreheader: "A different {0} account now signs in to your Balsm account.",
            ChangedIntro: "A different {0} account is now linked to your Balsm.health account and replaces the one you had before. You can sign in with the new {0} account or with your email. The previous one no longer works.",
            Chip: "SECURITY",
            NotYouTitle: "Wasn’t you?",
            NotYouBefore: "Unlink it in ",
            NotYouPath: "Profile › Account details › Connected accounts",
            NotYouAfter: ", then change your {0} password.",
            NoHealth: "This email never contains health information.",
            AmPm: "AM|PM",
            Utc: "UTC"),
        ["ar"] = new(
            LinkedTitle: "تم ربط {0} بحسابك",
            LinkedPreheader: "يمكنك الآن تسجيل الدخول إلى بلسم عبر {0} أو ببريدك الإلكتروني.",
            LinkedIntro: "أصبح تسجيل الدخول عبر {0} مرتبطًا بحسابك على بلسم. يمكنك الآن تسجيل الدخول عبر {0} أو ببريدك الإلكتروني.",
            ChangedTitle: "تغيّر حساب {0} لتسجيل الدخول",
            ChangedPreheader: "أصبح حساب {0} مختلف يسجّل الدخول إلى حسابك على بلسم.",
            ChangedIntro: "أصبح حساب {0} مختلف مرتبطًا بحسابك على بلسم بدلًا من الحساب السابق. يمكنك تسجيل الدخول بحساب {0} الجديد أو ببريدك الإلكتروني، ولم يعد الحساب السابق يعمل.",
            Chip: "تنبيه أمني",
            NotYouTitle: "لست أنت؟",
            NotYouBefore: "ألغِ الربط من ",
            NotYouPath: "الملف الشخصي › تفاصيل الحساب › الحسابات المرتبطة",
            NotYouAfter: "، ثم غيّر كلمة مرور {0}.",
            NoHealth: "لا تحتوي هذه الرسالة أبدًا على أي معلومات صحية.",
            AmPm: "ص|م",
            Utc: "بتوقيت UTC"),
    };

    /// <param name="layout">The language's layout file, or null to send a plain fallback.</param>
    /// <param name="language"><c>ar</c> for Arabic; anything else is English.</param>
    /// <param name="provider"><c>google</c> or <c>apple</c>.</param>
    /// <param name="deviceLabel">The signing-in device as the app names it (e.g. "Pixel 8"); its row is left out when blank.</param>
    /// <param name="at">When it was linked (UTC).</param>
    /// <param name="timeZone">The reader's IANA time zone as their device reported it; the time is shown in it,
    /// or in UTC (and labelled so) when it is missing or unknown.</param>
    /// <param name="replaced">True when it replaced a different account of the same provider.</param>
    public static OtpEmailMessage Render(
        string? layout, string? language, string provider, string? deviceLabel, DateTime at, bool replaced,
        string? timeZone = null)
    {
        var lang = language?.StartsWith("ar", StringComparison.OrdinalIgnoreCase) == true ? "ar" : "en";
        var w = Copy[lang];
        var name = OtpEmail.ProviderName(provider);
        string Text(string s) => WebUtility.HtmlEncode(string.Format(CultureInfo.InvariantCulture, s, name));
        var title = Text(replaced ? w.ChangedTitle : w.LinkedTitle);
        var intro = Text(replaced ? w.ChangedIntro : w.LinkedIntro);
        var notYou = $"{Text(w.NotYouBefore)}<b class=\"dm-t1 nw\" style=\"color:#2B2B25;font-weight:600;\">{Text(w.NotYouPath)}</b>{Text(w.NotYouAfter)}";
        var device = string.IsNullOrWhiteSpace(deviceLabel) ? null : deviceLabel.Trim();
        if (device is { Length: > MaxDeviceLength }) device = device[..MaxDeviceLength];

        if (layout is null)
        {
            var plain = $"<p><b>{title}</b></p><p>{intro}</p>"
                + (device is null ? "" : $"<p>{WebUtility.HtmlEncode(device)}</p>")
                + $"<p>{Time(at, timeZone, lang, w)}</p><p><b>{Text(w.NotYouTitle)}</b> {notYou}</p><p>{Text(w.NoHealth)}</p>";
            return new OtpEmailMessage(WebUtility.HtmlDecode(title), plain);
        }

        var html = device is null ? DropDeviceRow(layout) : layout;
        html = html
            .Replace("{{TITLE}}", title)
            .Replace("{{PREHEADER}}", Text(replaced ? w.ChangedPreheader : w.LinkedPreheader))
            .Replace("{{CHIP}}", Text(w.Chip))
            .Replace("{{INTRO}}", intro)
            .Replace("{{METHOD}}", WebUtility.HtmlEncode(name))
            .Replace("{{TIME}}", Time(at, timeZone, lang, w))
            .Replace("{{NOT_YOU_TITLE}}", Text(w.NotYouTitle))
            .Replace("{{NOT_YOU_BODY}}", notYou)
            .Replace("{{NO_HEALTH}}", Text(w.NoHealth))
            .Replace("{{YEAR}}", OtpEmail.Digits(at.Year, lang))
            // Last: the one value the person typed, so nothing in it reads as a placeholder.
            .Replace("{{DEVICE}}", WebUtility.HtmlEncode(device ?? string.Empty));
        return new OtpEmailMessage(WebUtility.HtmlDecode(title), html);
    }

    // "08/12/2026 · 11:25 PM" in the reader's zone, or "… UTC" without one; in Arabic with
    // Arabic-Indic digits and ص/م.
    private static string Time(DateTime at, string? timeZone, string lang, Words w)
    {
        var utc = at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : DateTime.SpecifyKind(at, DateTimeKind.Utc);
        var zone = FindZone(timeZone);
        var t = zone is null ? utc : TimeZoneInfo.ConvertTimeFromUtc(utc, zone);
        var hour12 = t.Hour % 12 == 0 ? 12 : t.Hour % 12;
        var ampm = w.AmPm.Split('|')[t.Hour < 12 ? 0 : 1];
        string D(int v, int width) => OtpEmail.Digits(v, lang).PadLeft(width, lang == "ar" ? '٠' : '0');
        var text = $"{D(t.Day, 2)}/{D(t.Month, 2)}/{D(t.Year, 4)} · {D(hour12, 1)}:{D(t.Minute, 2)} {ampm}";
        return WebUtility.HtmlEncode(zone is null ? $"{text} {w.Utc}" : text);
    }

    private static TimeZoneInfo? FindZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64) return null;
        return TimeZoneInfo.TryFindSystemTimeZoneById(id.Trim(), out var zone) ? zone : null;
    }

    private static string DropDeviceRow(string layout)
    {
        var start = layout.IndexOf(DeviceStart, StringComparison.Ordinal);
        var end = layout.IndexOf(DeviceEnd, StringComparison.Ordinal);
        return start < 0 || end < start ? layout : layout[..start] + layout[(end + DeviceEnd.Length)..];
    }
}
