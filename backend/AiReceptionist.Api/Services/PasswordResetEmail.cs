using System.Globalization;
using System.Net;

namespace AiReceptionist.Api.Services;

/// <summary>
/// The temporary-password email, as HTML and as plain text.
///
/// Written for mail apps rather than browsers: tables for layout, every style inline, no web fonts
/// it depends on and no images, so it looks the same in Gmail, Outlook and Apple Mail and still
/// reads properly with images blocked. Colours are the app's own (frontend/src/index.css).
/// </summary>
public static class PasswordResetEmail
{
    public record Content(string Subject, string Html, string Text);

    public record Details(
        string BrandName,
        string FullName,
        string Email,
        string TemporaryPassword,
        int ValidMinutes,
        string SignInUrl,
        DateTime RequestedAtUtc,
        string? RequestedFromIp);

    private const string Brand = "#00768c";       // --color-brand-strong
    private const string BrandBright = "#0097b2"; // --color-brand
    private const string BrandSoft = "#dff1f5";   // --color-brand-soft
    private const string Ink = "#12242a";
    private const string InkSoft = "#4c626c";
    private const string Muted = "#5c6f77";
    private const string Line = "#e0eaed";
    private const string Page = "#e9f1f3";
    private const string Font = "'Poppins','Segoe UI',Roboto,Helvetica,Arial,sans-serif";
    private const string Mono = "'SFMono-Regular',Consolas,'Liberation Mono',Menlo,monospace";

    public static Content Build(Details d)
    {
        var brand = Enc(d.BrandName);
        var firstName = Enc(FirstName(d.FullName));
        var email = Enc(d.Email);
        var code = Enc(d.TemporaryPassword);
        var url = Enc(d.SignInUrl);
        var validFor = Duration(d.ValidMinutes);
        var requested = d.RequestedAtUtc.ToString("d MMM yyyy, HH:mm 'UTC'", CultureInfo.InvariantCulture);
        var from = string.IsNullOrWhiteSpace(d.RequestedFromIp) ? "" : $" from IP address {Enc(d.RequestedFromIp)}";
        var initial = Enc(d.BrandName.Length > 0 ? d.BrandName[..1].ToUpperInvariant() : "F");

        var subject = $"Your temporary {d.BrandName} password";

        var html = $$"""
<!DOCTYPE html>
<html lang="en" xmlns="http://www.w3.org/1999/xhtml">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="x-apple-disable-message-reformatting">
<meta name="color-scheme" content="light">
<meta name="supported-color-schemes" content="light">
<title>{{Enc(subject)}}</title>
<style>
  @media (max-width: 600px) {
    .card { border-radius: 0 !important; border-left: 0 !important; border-right: 0 !important; }
    .pad { padding-left: 24px !important; padding-right: 24px !important; }
    .code { font-size: 28px !important; letter-spacing: 5px !important; }
    .btn { width: 100% !important; }
    .btn a { display: block !important; }
  }
</style>
</head>
<body style="margin:0;padding:0;background:{{Page}};-webkit-text-size-adjust:100%;">
<div style="display:none;max-height:0;overflow:hidden;opacity:0;color:transparent;">
  Your temporary password works once and expires in {{validFor}}. You'll choose a new one as soon as you sign in.
</div>
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" style="background:{{Page}};">
  <tr>
    <td align="center" style="padding:32px 12px;">
      <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" style="max-width:560px;">

        <!-- Brand -->
        <tr>
          <td style="padding:0 4px 20px;">
            <table role="presentation" cellpadding="0" cellspacing="0" border="0">
              <tr>
                <td width="36" height="36" align="center" valign="middle"
                    style="width:36px;height:36px;background:{{BrandBright}};border-radius:10px;font-family:{{Font}};font-size:18px;font-weight:700;color:#ffffff;line-height:36px;">{{initial}}</td>
                <td style="padding-left:10px;font-family:{{Font}};font-size:20px;font-weight:600;letter-spacing:-0.3px;color:{{Ink}};">{{brand}}</td>
              </tr>
            </table>
          </td>
        </tr>

        <!-- Card -->
        <tr>
          <td class="card" style="background:#ffffff;border:1px solid {{Line}};border-radius:18px;overflow:hidden;">
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0">
              <tr><td height="4" style="height:4px;line-height:4px;font-size:0;background:{{BrandBright}};">&nbsp;</td></tr>
              <tr>
                <td class="pad" style="padding:36px 40px 8px;font-family:{{Font}};">
                  <h1 style="margin:0 0 14px;font-size:22px;line-height:30px;font-weight:600;color:{{Ink}};">Your temporary password</h1>
                  <p style="margin:0 0 12px;font-size:15px;line-height:24px;color:{{InkSoft}};">Hi {{firstName}},</p>
                  <p style="margin:0;font-size:15px;line-height:24px;color:{{InkSoft}};">
                    We received a request to reset the password for your {{brand}} account
                    (<span style="color:{{Ink}};font-weight:600;">{{email}}</span>).
                    Sign in with the temporary password below and you'll be asked to choose a new one straight away.
                  </p>
                </td>
              </tr>

              <!-- Code -->
              <tr>
                <td class="pad" style="padding:24px 40px 8px;">
                  <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0"
                         style="background:{{BrandSoft}};border:1px dashed {{BrandBright}};border-radius:14px;">
                    <tr>
                      <td align="center" style="padding:20px 16px 6px;font-family:{{Font}};font-size:11px;font-weight:700;letter-spacing:1.6px;text-transform:uppercase;color:{{Brand}};">
                        Temporary password
                      </td>
                    </tr>
                    <tr>
                      <td align="center" class="code"
                          style="padding:0 16px 20px;font-family:{{Mono}};font-size:34px;line-height:44px;font-weight:700;letter-spacing:7px;color:{{Ink}};">
                        {{code}}
                      </td>
                    </tr>
                  </table>
                </td>
              </tr>

              <!-- Facts -->
              <tr>
                <td class="pad" style="padding:8px 40px 4px;">
                  <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0">
                    <tr>
                      <td width="50%" style="padding:6px 6px 6px 0;font-family:{{Font}};font-size:13px;line-height:20px;color:{{Muted}};">
                        Expires in<br><span style="font-size:14px;font-weight:600;color:{{Ink}};">{{validFor}}</span>
                      </td>
                      <td width="50%" style="padding:6px 0 6px 6px;font-family:{{Font}};font-size:13px;line-height:20px;color:{{Muted}};">
                        Can be used<br><span style="font-size:14px;font-weight:600;color:{{Ink}};">Once only</span>
                      </td>
                    </tr>
                  </table>
                </td>
              </tr>

              <!-- Button -->
              <tr>
                <td class="pad" align="left" style="padding:22px 40px 8px;">
                  <table role="presentation" cellpadding="0" cellspacing="0" border="0" class="btn">
                    <tr>
                      <td align="center" bgcolor="{{Brand}}" style="border-radius:12px;">
                        <a href="{{url}}" target="_blank"
                           style="display:inline-block;padding:14px 28px;font-family:{{Font}};font-size:15px;font-weight:600;color:#ffffff;text-decoration:none;border-radius:12px;">
                          Sign in to {{brand}}
                        </a>
                      </td>
                    </tr>
                  </table>
                </td>
              </tr>

              <!-- Steps -->
              <tr>
                <td class="pad" style="padding:22px 40px 8px;font-family:{{Font}};">
                  <p style="margin:0 0 10px;font-size:14px;font-weight:600;color:{{Ink}};">What happens next</p>
                  <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0">
                    {{Step(1, "Enter your email and the temporary password on the sign-in page.")}}
                    {{Step(2, "Choose a new password. You'll be signed in once it's saved.")}}
                    {{Step(3, "The temporary password stops working the moment it's used.")}}
                  </table>
                </td>
              </tr>

              <!-- Not you -->
              <tr>
                <td class="pad" style="padding:20px 40px 36px;">
                  <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0"
                         style="background:#f6f9fa;border:1px solid {{Line}};border-radius:12px;">
                    <tr>
                      <td style="padding:16px 18px;font-family:{{Font}};font-size:13px;line-height:21px;color:{{InkSoft}};">
                        <strong style="color:{{Ink}};">Didn't ask for this?</strong>
                        You can ignore this email. Your current password still works, and this one expires on its own.
                        <br><span style="color:{{Muted}};">Requested {{requested}}{{from}}.</span>
                      </td>
                    </tr>
                  </table>
                </td>
              </tr>
            </table>
          </td>
        </tr>

        <!-- Footer -->
        <tr>
          <td style="padding:22px 8px 0;font-family:{{Font}};font-size:12px;line-height:19px;color:{{Muted}};text-align:center;">
            Sent by {{brand}} because a password reset was requested for {{email}}.<br>
            For your security, {{brand}} will never ask you for this password by phone or chat.
            <br><br>
            Button not working? Paste this into your browser:<br>
            <a href="{{url}}" style="color:{{Brand}};text-decoration:underline;word-break:break-all;">{{url}}</a>
          </td>
        </tr>
      </table>
    </td>
  </tr>
</table>
</body>
</html>
""";

        var text = $"""
Your temporary {d.BrandName} password

Hi {FirstName(d.FullName)},

We received a request to reset the password for your {d.BrandName} account ({d.Email}).

Temporary password: {d.TemporaryPassword}

- Expires in {validFor}
- Works once only

What happens next
1. Enter your email and the temporary password on the sign-in page: {d.SignInUrl}
2. Choose a new password. You'll be signed in once it's saved.
3. The temporary password stops working the moment it's used.

Didn't ask for this? You can ignore this email. Your current password still works, and this one expires on its own.
Requested {requested}{(string.IsNullOrWhiteSpace(d.RequestedFromIp) ? "" : $" from IP address {d.RequestedFromIp}")}.

For your security, {d.BrandName} will never ask you for this password by phone or chat.
""";

        return new Content(subject, html, text);
    }

    private static string Step(int number, string text) => $"""
                    <tr>
                      <td width="30" valign="top" style="padding:0 0 10px;">
                        <div style="width:22px;height:22px;border-radius:11px;background:{BrandSoft};color:{Brand};font-family:{Font};font-size:12px;font-weight:700;line-height:22px;text-align:center;">{number}</div>
                      </td>
                      <td valign="top" style="padding:1px 0 10px;font-family:{Font};font-size:14px;line-height:21px;color:{InkSoft};">{Enc(text)}</td>
                    </tr>
""";

    private static string FirstName(string fullName)
    {
        var first = fullName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return string.IsNullOrEmpty(first) ? "there" : first;
    }

    private static string Duration(int minutes) =>
        minutes % 60 == 0 && minutes >= 60
            ? (minutes == 60 ? "1 hour" : $"{minutes / 60} hours")
            : $"{minutes} minutes";

    private static string Enc(string? value) => WebUtility.HtmlEncode(value ?? "");
}
