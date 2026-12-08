namespace Balsm.Infrastructure.Auth;

/// <summary>
/// The heads-up sent to an account when an Apple or Google account was linked
/// to it at sign-in, in English or Arabic (right-to-left): what was linked, that
/// email sign-in still works, and how to undo it if it was not them. No link and
/// no code: undoing happens in the app, signed in.
/// </summary>
public static class ProviderLinkedEmail
{
    private sealed record Words(
        string Subject, string Title, string Intro, string IntroOnDevice, string StillWorks, string NotYouTitle, string NotYouBody,
        string NoHealthData);

    private static readonly Dictionary<string, Words> Copy = new()
    {
        ["en"] = new(
            Subject: "{0} was linked to your Balsm account",
            Title: "{0} is now linked",
            Intro: "Someone signed in to your Balsm account with {0}, so we linked {0} to your account.",
            IntroOnDevice: "Someone signed in to your Balsm account with {0} on {1}, so we linked {0} to your account.",
            StillWorks: "You can now sign in with {0} or with your email.",
            NotYouTitle: "Wasn't you?",
            NotYouBody: "Unlink {0} in Profile › Account details › Connected accounts, and change your {0} password.",
            NoHealthData: "This email never contains health information."),
        ["ar"] = new(
            Subject: "تم ربط {0} بحسابك في بلسم",
            Title: "تم ربط {0}",
            Intro: "سجّل أحدهم الدخول إلى حسابك في بلسم باستخدام {0}، فربطنا {0} بحسابك.",
            IntroOnDevice: "سجّل أحدهم الدخول إلى حسابك في بلسم باستخدام {0} على {1}، فربطنا {0} بحسابك.",
            StillWorks: "يمكنك الآن الدخول بـ {0} أو ببريدك.",
            NotYouTitle: "ليس أنت؟",
            NotYouBody: "ألغِ ربط {0} من الملف الشخصي › بيانات الحساب › الحسابات المرتبطة، وغيّر كلمة مرور {0}.",
            NoHealthData: "لا تحتوي هذه الرسالة على أي بيانات صحية."),
    };

    /// <param name="language"><c>ar</c> for Arabic; anything else is English.</param>
    /// <param name="provider"><c>google</c> or <c>apple</c>.</param>
    /// <param name="deviceLabel">The signing-in device as the app names it (e.g. "Pixel 8"), if known.</param>
    public static OtpEmailMessage Render(string? language, string provider, string? deviceLabel = null)
    {
        var lang = language == "ar" ? "ar" : "en";
        var dir = lang == "ar" ? "rtl" : "ltr";
        var align = lang == "ar" ? "right" : "left";
        var name = provider == "apple" ? "Apple" : "Google";
        var w = Copy[lang];
        var device = string.IsNullOrWhiteSpace(deviceLabel)
            ? null
            : System.Net.WebUtility.HtmlEncode(deviceLabel.Trim()[..Math.Min(deviceLabel.Trim().Length, 60)]);
        string F(string s) => string.Format(System.Globalization.CultureInfo.InvariantCulture, s, name, device);
        var intro = device is null ? F(w.Intro) : $"{F(w.IntroOnDevice)}";

        var html = $"""
            <!doctype html><html lang="{lang}" dir="{dir}"><head><meta charset="utf-8"></head>
            <body style="margin:0;padding:24px;background:#f5f7fa">
            <div lang="{lang}" dir="{dir}" style="max-width:520px;margin:0 auto;background:#fff;border-radius:12px;padding:24px;font-family:system-ui,-apple-system,'Segoe UI',Tahoma,sans-serif;color:#14202b;text-align:{align}">
            <h1 style="font-size:20px;margin:0 0 12px">{F(w.Title)}</h1>
            <p>{intro}</p>
            <p>{F(w.StillWorks)}</p>
            <hr style="border:0;border-top:1px solid #e3e8ee;margin:24px 0">
            <h2 style="font-size:16px;margin:0 0 8px">{w.NotYouTitle}</h2>
            <p style="font-size:14px">{F(w.NotYouBody)}</p>
            <p style="font-size:12px;color:#4a5865">{w.NoHealthData}</p>
            </div></body></html>
            """;
        return new OtpEmailMessage(F(w.Subject), html);
    }
}
