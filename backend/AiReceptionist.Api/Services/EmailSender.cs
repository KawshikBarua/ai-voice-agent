using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Text;

namespace AiReceptionist.Api.Services;

/// <summary>An email with both an HTML body and a plain-text one. Mail apps that cannot or will
/// not show HTML fall back to the text, so both must carry everything the reader needs.</summary>
public record EmailMessage(string To, string? ToName, string Subject, string Html, string Text);

/// <summary>The Smtp section of appsettings.</summary>
public class SmtpOptions
{
    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    public string? User { get; set; }
    public string? Password { get; set; }
    public string? FromAddress { get; set; }
    public string? FromName { get; set; }
    /// <summary>STARTTLS. On by default; only a local test server (smtp4dev, Papercut) wants it off.</summary>
    public bool EnableSsl { get; set; } = true;

    public bool Configured => !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(FromAddress);
}

public interface IEmailSender
{
    /// <summary>False when no SMTP server is set up, so nothing can be sent.</summary>
    bool Configured { get; }

    Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default);
}

/// <summary>
/// Sends through the SMTP server in appsettings (Smtp:*) with the framework's own client, so no
/// package is needed. That client speaks STARTTLS, which is what port 587 expects; it cannot do
/// the implicit TLS of port 465, so use 587 with providers that offer both.
/// </summary>
public class SmtpEmailSender : IEmailSender
{
    private readonly SmtpOptions _options;

    public SmtpEmailSender(SmtpOptions options) => _options = options;

    public bool Configured => _options.Configured;

    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
    {
        if (!Configured)
            throw new InvalidOperationException("SMTP is not configured (Smtp:Host and Smtp:FromAddress).");

        using var mail = new MailMessage
        {
            From = new MailAddress(_options.FromAddress!.Trim(), _options.FromName?.Trim()),
            Subject = message.Subject,
            SubjectEncoding = Encoding.UTF8,
            BodyEncoding = Encoding.UTF8,
            // The text part is the body; the HTML rides as the preferred alternative, which is
            // the multipart/alternative layout every mail app understands.
            Body = message.Text,
            IsBodyHtml = false,
        };
        mail.To.Add(new MailAddress(message.To, message.ToName));
        mail.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(
            message.Html, Encoding.UTF8, MediaTypeNames.Text.Html));

        using var client = new SmtpClient(_options.Host!.Trim(), _options.Port)
        {
            EnableSsl = _options.EnableSsl,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            Timeout = 20_000,
        };
        if (!string.IsNullOrWhiteSpace(_options.User))
            client.Credentials = new NetworkCredential(_options.User.Trim(), _options.Password);

        await client.SendMailAsync(mail, cancellationToken);
    }
}
