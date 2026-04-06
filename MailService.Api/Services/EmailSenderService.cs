using MailKit.Net.Smtp;
using MailKit.Security;
using MailService.Api.Configuration;
using MimeKit;

namespace MailService.Api.Services;

public sealed class EmailSenderService(ILogger<EmailSenderService> logger)
{
    /// <summary>
    /// Sends an e-mail using a specific SMTP configuration.
    /// </summary>
    /// <param name="smtp">SMTP server and sender configuration.</param>
    /// <param name="toEmails">One or more recipient e-mail addresses.</param>
    /// <param name="subject">E-mail subject.</param>
    /// <param name="plainTextBody">Optional plain text body.</param>
    /// <param name="htmlBody">Optional HTML body.</param>
    public async Task SendAsync(
        SmtpServerConfiguration smtp,
        IReadOnlyList<string> toEmails,
        string subject,
        string? plainTextBody,
        string? htmlBody)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(smtp.FromName, smtp.FromEmail));

        foreach (var toEmail in toEmails)
        {
            message.To.Add(new MailboxAddress(string.Empty, toEmail));
        }

        message.Subject = subject;
        message.Body = new BodyBuilder
        {
            TextBody = plainTextBody,
            HtmlBody = htmlBody
        }.ToMessageBody();

        using var client = new SmtpClient();

        // Assumption: environments with self-signed certs should still be able to send mail.
        client.ServerCertificateValidationCallback = (_, _, _, _) => true;

        var socketOptions = smtp.EnableSsl ? SecureSocketOptions.Auto : SecureSocketOptions.None;
        await client.ConnectAsync(smtp.Host, smtp.Port, socketOptions).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(smtp.Username))
        {
            await client.AuthenticateAsync(smtp.Username, smtp.Password).ConfigureAwait(false);
        }

        await client.SendAsync(message).ConfigureAwait(false);
        await client.DisconnectAsync(true).ConfigureAwait(false);

        logger.LogInformation("Mail sent from {From} to {RecipientCount} recipients.", smtp.FromEmail, toEmails.Count);
    }
}
