using System.Net;

namespace Balsm.Infrastructure.Auth;

/// <summary>
/// The account-deletion confirmation email in English or Arabic (right-to-left):
/// the confirm link, and a "Didn't request this?" section with a cancel link,
/// the 24-hour expiry and advice to change the password.
/// </summary>
public static class DeletionEmail
{
    private sealed record Words(
        string Subject, string Title, string Intro, string Button, string LinkNote,
        string NotYouTitle, string NotYouBody, string CancelLink, string Password);

    private static readonly Dictionary<string, Words> Copy = new()
    {
        ["en"] = new(
            Subject: "Confirm deleting your Balsm account",
            Title: "Delete your Balsm account?",
            Intro: "We received a request to delete your Balsm account.",
            Button: "Confirm account deletion",
            LinkNote: "The link works once and expires in 24 hours. After you confirm, you have 7 days to cancel in the app.",
            NotYouTitle: "Didn't request this?",
            NotYouBody: "You can safely ignore this email: nothing is deleted unless the link above is used, and it expires in 24 hours.",
            CancelLink: "Cancel this request",
            Password: "If you think someone else has access to your account, change your password in the Balsm app."),
        ["ar"] = new(
            Subject: "تأكيد حذف حسابك على بلسم",
            Title: "هل تريد حذف حسابك على بلسم؟",
            Intro: "تلقّينا طلبًا لحذف حسابك على بلسم.",
            Button: "تأكيد حذف الحساب",
            LinkNote: "يعمل الرابط مرة واحدة وتنتهي صلاحيته خلال 24 ساعة. بعد التأكيد، لديك 7 أيام للإلغاء من التطبيق.",
            NotYouTitle: "لم تطلب هذا؟",
            NotYouBody: "يمكنك تجاهل هذه الرسالة بأمان: لن يُحذف أي شيء ما لم يُستخدم الرابط أعلاه، وتنتهي صلاحيته خلال 24 ساعة.",
            CancelLink: "إلغاء هذا الطلب",
            Password: "إذا كنت تظن أن شخصًا آخر يستطيع الدخول إلى حسابك، فغيّر كلمة المرور من تطبيق بلسم."),
    };

    /// <param name="language"><c>ar</c> for Arabic; anything else is English.</param>
    public static OtpEmailMessage Render(string language, string confirmUrl, string cancelUrl)
    {
        var lang = language == "ar" ? "ar" : "en";
        var dir = lang == "ar" ? "rtl" : "ltr";
        var align = lang == "ar" ? "right" : "left";
        var w = Copy[lang];
        var confirm = WebUtility.HtmlEncode(confirmUrl);
        var cancel = WebUtility.HtmlEncode(cancelUrl);

        var html = $"""
            <!doctype html><html lang="{lang}" dir="{dir}"><head><meta charset="utf-8"></head>
            <body style="margin:0;padding:24px;background:#f5f7fa">
            <div lang="{lang}" dir="{dir}" style="max-width:520px;margin:0 auto;background:#fff;border-radius:12px;padding:24px;font-family:system-ui,-apple-system,'Segoe UI',Tahoma,sans-serif;color:#14202b;text-align:{align}">
            <h1 style="font-size:20px;margin:0 0 12px">{w.Title}</h1>
            <p>{w.Intro}</p>
            <p style="margin:24px 0"><a href="{confirm}" style="background:#D44A3C;color:#fff;text-decoration:none;border-radius:8px;padding:12px 20px;display:inline-block">{w.Button}</a></p>
            <p style="color:#4a5865;font-size:14px">{w.LinkNote}</p>
            <hr style="border:0;border-top:1px solid #e3e8ee;margin:24px 0">
            <h2 style="font-size:16px;margin:0 0 8px">{w.NotYouTitle}</h2>
            <p style="font-size:14px">{w.NotYouBody}</p>
            <p style="font-size:14px"><a href="{cancel}" style="color:#1283FF">{w.CancelLink}</a></p>
            <p style="font-size:14px">{w.Password}</p>
            </div></body></html>
            """;
        return new OtpEmailMessage(w.Subject, html);
    }
}
