namespace Balsm.Infrastructure.Auth;

/// <summary>
/// The heads-up sent to an account when an Apple or Google account was linked
/// to it at sign-in, in English or Arabic (right-to-left): what was linked, that
/// email sign-in still works, and how to undo it if it was not them. No link and
/// no code: undoing happens in the app, signed in.
/// </summary>
public static class ProviderLinkedEmail
{
    private sealed record Words(string Subject, string Title, string Intro, string StillWorks, string NotYouTitle, string NotYouBody);

    private static readonly Dictionary<string, Words> Copy = new()
    {
        ["en"] = new(
            Subject: "{0} was linked to your Balsm account",
            Title: "{0} is now linked",
            Intro: "You can now sign in to your Balsm account with {0}. It was linked after the code we emailed you was entered in the Balsm app.",
            StillWorks: "Your email sign-in works as before.",
            NotYouTitle: "Wasn't you?",
            NotYouBody: "Sign in to Balsm with your email, go to Profile › Account details › Connected accounts and remove {0}. Then change your password and keep your email account secure."),
        ["ar"] = new(
            Subject: "تم ربط {0} بحسابك في بلسم",
            Title: "تم ربط {0}",
            Intro: "يمكنك الآن تسجيل الدخول إلى حسابك في بلسم باستخدام {0}. تم الربط بعد إدخال الرمز الذي أرسلناه إلى بريدك في تطبيق بلسم.",
            StillWorks: "تسجيل الدخول ببريدك يعمل كما كان.",
            NotYouTitle: "لم تكن أنت؟",
            NotYouBody: "سجّل الدخول إلى بلسم ببريدك، ثم انتقل إلى الملف الشخصي › تفاصيل الحساب › الحسابات المرتبطة وأزل {0}. بعد ذلك غيّر كلمة المرور وأمّن حساب بريدك."),
    };

    /// <param name="language"><c>ar</c> for Arabic; anything else is English.</param>
    /// <param name="provider"><c>google</c> or <c>apple</c>.</param>
    public static OtpEmailMessage Render(string? language, string provider)
    {
        var lang = language == "ar" ? "ar" : "en";
        var dir = lang == "ar" ? "rtl" : "ltr";
        var align = lang == "ar" ? "right" : "left";
        var name = provider == "apple" ? "Apple" : "Google";
        var w = Copy[lang];
        string F(string s) => string.Format(System.Globalization.CultureInfo.InvariantCulture, s, name);

        var html = $"""
            <!doctype html><html lang="{lang}" dir="{dir}"><head><meta charset="utf-8"></head>
            <body style="margin:0;padding:24px;background:#f5f7fa">
            <div lang="{lang}" dir="{dir}" style="max-width:520px;margin:0 auto;background:#fff;border-radius:12px;padding:24px;font-family:system-ui,-apple-system,'Segoe UI',Tahoma,sans-serif;color:#14202b;text-align:{align}">
            <h1 style="font-size:20px;margin:0 0 12px">{F(w.Title)}</h1>
            <p>{F(w.Intro)}</p>
            <p>{w.StillWorks}</p>
            <hr style="border:0;border-top:1px solid #e3e8ee;margin:24px 0">
            <h2 style="font-size:16px;margin:0 0 8px">{w.NotYouTitle}</h2>
            <p style="font-size:14px">{F(w.NotYouBody)}</p>
            </div></body></html>
            """;
        return new OtpEmailMessage(F(w.Subject), html);
    }
}
