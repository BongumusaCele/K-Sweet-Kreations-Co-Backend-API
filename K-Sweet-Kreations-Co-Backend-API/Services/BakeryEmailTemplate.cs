using System.Net;
using System.Text;
using K_Sweet_Kreations_Co_Backend_API.Models;

namespace K_Sweet_Kreations_Co_Backend_API.Services;

public static class BakeryEmailTemplate
{
    public static string Render(EmailDelivery email, IConfiguration configuration)
    {
        static string H(string? value) => WebUtility.HtmlEncode(value ?? "");
        var origin = (configuration["Brevo:WebsiteUrl"] ?? "").TrimEnd('/');
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var site) || site.Scheme is not ("https" or "http") || site.UserInfo.Length > 0)
            throw new InvalidOperationException("A valid email website URL is required.");
        var team = email.EventKey.EndsWith("/business", StringComparison.Ordinal);
        var enquiry = email.EventKey.StartsWith("enquiry/", StringComparison.Ordinal);
        var quote = email.EventKey.StartsWith("quote/", StringComparison.Ordinal) || email.EventKey.StartsWith("request/", StringComparison.Ordinal);
        var action = team ? "Open bakery workspace" : enquiry ? "Contact the bakery" : quote ? "View your cake request" : "View your order";
        var actionUrl = origin + "/" + (team ? "#account" : enquiry ? "#contact" : "#tracking");
        var privateLine = email.TextBody.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.StartsWith("View your order securely: ", StringComparison.Ordinal));
        if (!team && privateLine != null)
        {
            var link = privateLine["View your order securely: ".Length..];
            if (link.StartsWith(origin + "/#track/link.", StringComparison.Ordinal) && Uri.TryCreate(link, UriKind.Absolute, out _)) actionUrl = link;
        }
        var subject = email.Subject.StartsWith("[TEST STORE] ", StringComparison.Ordinal) ? email.Subject[13..] : email.Subject;
        var test = configuration.GetValue<bool>("Website:TestMode") || email.Subject.StartsWith("[TEST STORE]", StringComparison.Ordinal);
        var content = new StringBuilder();
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Guest access code", "Tracking code", "Reference", "Customer", "Order total", "Payment received", "Balance outstanding", "Requested collection", "Current status", "Size", "Flavour", "Filling", "Quoted price", "Accept before" };
        foreach (var value in email.TextBody.Replace("\r", "").Split('\n'))
        {
            var line = value.Trim();
            if (line.StartsWith("View your order securely:", StringComparison.Ordinal) || line.Length == 0 || line == "K Sweet Kreations Co." || line.StartsWith("TEST STORE -", StringComparison.Ordinal) ||
                line.StartsWith("Sign in to the bakery dashboard:", StringComparison.Ordinal) || line.StartsWith("View your orders (sign in", StringComparison.Ordinal) ||
                line == origin + "/#tracking" || line == origin + "/#account" || line == "This is a service update about your order or enquiry.") continue;
            var separator = line.IndexOf(':');
            if (separator > 0 && labels.Contains(line[..separator]))
            {
                content.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"margin:0 0 8px;background:#f6eef8;border-radius:8px\"><tr><td width=\"42%\" style=\"padding:12px 14px;font:13px Arial,sans-serif;color:#745f7e;vertical-align:top\">")
                    .Append(H(line[..separator])).Append("</td><td style=\"padding:12px 14px;font:600 14px Arial,sans-serif;color:#392345;word-break:break-word\">")
                    .Append(H(line[(separator + 1)..].Trim())).Append("</td></tr></table>");
            }
            else content.Append("<p style=\"margin:0 0 16px;font:15px/1.8 Arial,sans-serif;color:#705c79;overflow-wrap:anywhere\">").Append(H(line)).Append("</p>");
        }
        var sandbox = test ? "<tr><td style=\"padding:13px 28px;background:#fff2d3;color:#60400e;text-align:center;font:12px/1.6 Arial,sans-serif\"><strong>TEST STORE · STITCH SANDBOX</strong><br>No real money is collected. Test orders will not be fulfilled.</td></tr>" : "";
        var helper = team ? "Sign in with your bakery account to review the details." : enquiry ? "You can reply to this email to reach our bakery." : privateLine != null ? "Open your private order link; no account is needed. The link expires after 14 days. If it expires, request a new one from Track an order." : "Sign in to view your order or quote. Guests can enter the tracking code saved at checkout.";
        return $$"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><meta name="color-scheme" content="light"><title>{{H(email.Subject)}}</title></head>
            <body style="margin:0;padding:0;background:#fcfafc;color:#392345;-webkit-text-size-adjust:100%">
            <div style="display:none;max-height:0;overflow:hidden;opacity:0;color:#fcfafc">{{H(subject)}} · K Sweet Kreations Co.</div>
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" bgcolor="#fcfafc"><tr><td align="center" style="padding:28px 12px">
            <!--[if mso]><table role="presentation" width="600"><tr><td><![endif]-->
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="max-width:600px;border:1px solid #ecdfef;border-radius:18px;overflow:hidden;background:#ffffff">
              <tr><td align="center" bgcolor="#4a285a" style="padding:10px 20px;color:#ffffff;font:11px Arial,sans-serif;letter-spacing:.5px">MADE WITH LOVE. COLLECTED WITH A SMILE.</td></tr>
              <tr><td align="center" bgcolor="#ae64b1" style="padding:30px 20px;background:#ae64b1">
                <a href="{{H(origin)}}" style="text-decoration:none"><img src="{{H(origin)}}/images/ksweet-logo.jpeg" width="88" height="88" alt="K Sweet Kreations Co. logo" style="display:block;width:88px;height:88px;border:0;border-radius:50%;background:#ffffff;margin:0 auto 14px"></a>
                <p style="margin:0;color:#ffffff;font:italic 600 34px Georgia,'Times New Roman',serif">K Sweet</p>
                <p style="margin:6px 0 0;color:#ffffff;font:10px Arial,sans-serif;letter-spacing:3px">KREATIONS CO.</p>
              </td></tr>
              {{sandbox}}
              <tr><td style="padding:32px 24px 24px">
                <p style="margin:0 0 12px;color:#a15baa;font:700 10px Arial,sans-serif;letter-spacing:2px">{{(team ? "FROM YOUR BAKERY WORKSPACE" : "A LITTLE SWEET UPDATE")}}</p>
                <h1 style="margin:0 0 24px;color:#392345;font:600 32px/1.2 Georgia,'Times New Roman',serif;overflow-wrap:anywhere">{{H(subject)}}</h1>
                {{content}}
                <table role="presentation" cellpadding="0" cellspacing="0" style="margin:26px 0 14px"><tr><td bgcolor="#4a285a" style="border-radius:8px;text-align:center;mso-padding-alt:15px 24px"><a href="{{H(actionUrl)}}" target="_blank" style="display:inline-block;padding:15px 24px;border:1px solid #4a285a;border-radius:8px;background:#4a285a;color:#ffffff;text-decoration:none;font:600 14px Arial,sans-serif;mso-padding-alt:0">{{H(action)}}</a></td></tr></table>
                <p style="margin:0;color:#806d89;font:12px/1.7 Arial,sans-serif">{{H(helper)}}</p>
              </td></tr>
              <tr><td bgcolor="#f3eaf5" style="padding:22px 24px;color:#6e5579;font:13px/1.8 Arial,sans-serif"><strong style="color:#4a285a">Made for your sweet moments.</strong><br>Collection only · Migson Manor, Lenasia South<br>Mon–Fri 09:00–17:00 · Saturday 09:00–15:00<br><a href="{{H(origin)}}/#contact" style="color:#743c87;text-decoration:underline">Contact our bakery</a> &nbsp;·&nbsp; <a href="{{H(origin)}}/#policies" style="color:#743c87;text-decoration:underline">Ordering policies</a></td></tr>
              <tr><td align="center" bgcolor="#4a285a" style="padding:24px 18px;color:#ffffff;font:12px/1.8 Arial,sans-serif"><p style="margin:0 0 10px;font:italic 25px Georgia,serif">A little joy. A lot of love.</p><a href="https://www.instagram.com/ksweet_kreationsco/" style="color:#ffffff;text-decoration:underline">Instagram</a> &nbsp;·&nbsp; <a href="https://www.tiktok.com/@ksweetkreationsco" style="color:#ffffff;text-decoration:underline">TikTok</a><br><span style="color:#e5d3eb;font-size:11px">© {{DateTime.UtcNow.Year}} K Sweet Kreations Co.</span></td></tr>
            </table>
            <!--[if mso]></td></tr></table><![endif]-->
            <p style="max-width:560px;margin:16px auto 0;color:#88768f;font:11px/1.7 Arial,sans-serif;text-align:center">This is a service update about your order or enquiry. Need help? Reply to this email.</p>
            </td></tr></table></body></html>
            """;
    }
}
