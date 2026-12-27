using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MailService.Api.Configuration;
using Microsoft.Extensions.Options;
using MimeKit;

namespace MailService.Api.Services;

public sealed class SmtpEmailProvider(IOptions<MailServiceOptions> options, ILogger<SmtpEmailProvider> logger) : IEmailProvider
{
    private static readonly TimeSpan DisconnectTimeout = TimeSpan.FromSeconds(5);

    public EmailProviderKind Kind => EmailProviderKind.Smtp;

    public async Task<string?> SendAsync(
        OutgoingEmail email,
        SenderEmailConfiguration sender,
        Action beforeTransmission,
        CancellationToken cancellationToken)
    {
        var smtp = sender.Smtp!;
        using var message = CreateMessage(email, sender.FromName);
        using var client = new TransmissionTrackingSmtpClient { Timeout = (int)options.Value.AttemptTimeout.TotalMilliseconds };

#pragma warning disable CA5359 // Known issue F-01 in findings.md, deliberately left unchanged.
        client.ServerCertificateValidationCallback = (_, _, _, _) => true;
#pragma warning restore CA5359

        string response;
        try
        {
            // Known issue F-02 in findings.md, deliberately left unchanged: Auto falls back to an unencrypted connection.
            var socketOptions = smtp.EnableSsl ? SecureSocketOptions.Auto : SecureSocketOptions.None;
            await client.ConnectAsync(smtp.Host, smtp.Port, socketOptions, cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(smtp.Username))
            {
                await client.AuthenticateAsync(smtp.Username, smtp.Password ?? string.Empty, cancellationToken).ConfigureAwait(false);
            }

            beforeTransmission();
            response = await client.SendAsync(message, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (Classify(ex, client.MessageMayHaveBeenReceived) is { } failure)
        {
            throw failure;
        }

        await DisconnectAsync(client).ConfigureAwait(false);
        return response;
    }

    private static MimeMessage CreateMessage(OutgoingEmail email, string fromName)
    {
        var message = new MimeMessage
        {
            // Identical for every attempt, and free of the server's host name that MimeKit would use by default.
            MessageId = $"{email.DeliveryId:N}@{email.FromEmail[(email.FromEmail.LastIndexOf('@') + 1)..]}",
            Date = email.CreatedAt,
            Subject = email.Subject,
            Body = new BodyBuilder { TextBody = email.PlainTextBody, HtmlBody = email.HtmlBody }.ToMessageBody()
        };
        message.From.Add(new MailboxAddress(fromName, email.FromEmail));
        message.To.Add(new MailboxAddress(string.Empty, email.ToEmail));
        return message;
    }

    private static DeliveryException? Classify(Exception exception, bool messageMayHaveBeenReceived)
    {
        // A reply from the server is always a definite answer, whatever has been transmitted before.
        if (FindReply(exception) is { } reply)
        {
            var kind = (int)reply.StatusCode < 500
                ? DeliveryFailureKind.Transient
                : exception is AuthenticationException || reply.ErrorCode == SmtpErrorCode.SenderNotAccepted
                    ? DeliveryFailureKind.ProviderConfiguration
                    : DeliveryFailureKind.Rejected;
            return new DeliveryException(kind, $"SMTP {(int)reply.StatusCode}: {reply.Message}", exception);
        }

        return exception switch
        {
            IOException or System.Net.Sockets.SocketException or TimeoutException or OperationCanceledException or SmtpProtocolException =>
                messageMayHaveBeenReceived
                    ? new DeliveryException(DeliveryFailureKind.OutcomeUnknown, "The connection was lost while the SMTP server was receiving the message.", exception)
                    : new DeliveryException(DeliveryFailureKind.Transient, $"The SMTP server could not be reached: {exception.Message}", exception),

            SslHandshakeException { InnerException: IOException or System.Net.Sockets.SocketException } =>
                new DeliveryException(DeliveryFailureKind.Transient, "The TLS handshake with the SMTP server was interrupted.", exception),

            AuthenticationException or SslHandshakeException or ServiceNotAuthenticatedException or NotSupportedException =>
                new DeliveryException(DeliveryFailureKind.ProviderConfiguration, $"The SMTP server refused the login or connection settings: {exception.Message}", exception),

            _ => null
        };
    }

    private static SmtpCommandException? FindReply(Exception? exception) =>
        exception is null ? null : exception as SmtpCommandException ?? FindReply(exception.InnerException);

    /// <summary>
    /// Says goodbye politely. The message is already accepted, so nothing that happens here may change the result.
    /// </summary>
    private async Task DisconnectAsync(SmtpClient client)
    {
        using var timeout = new CancellationTokenSource(DisconnectTimeout);
        try
        {
            await client.DisconnectAsync(quit: true, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "SMTP disconnect failed after the message was accepted.");
        }
    }

    /// <summary>
    /// The message content is sent only after a recipient is accepted. Until then, a lost connection is safe to retry.
    /// </summary>
    private sealed class TransmissionTrackingSmtpClient : SmtpClient
    {
        public bool MessageMayHaveBeenReceived { get; private set; }

        protected override void OnRecipientAccepted(MimeMessage message, MailboxAddress mailbox, SmtpResponse response)
        {
            MessageMayHaveBeenReceived = true;
            base.OnRecipientAccepted(message, mailbox, response);
        }
    }
}
