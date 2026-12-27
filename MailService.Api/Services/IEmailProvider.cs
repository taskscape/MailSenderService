using MailService.Api.Configuration;

namespace MailService.Api.Services;

/// <summary>
/// One e-mail to one recipient.
/// </summary>
/// <param name="DeliveryId">Stable across attempts, so providers and mail systems can recognise a repeated message.</param>
public sealed record OutgoingEmail(
    Guid DeliveryId,
    string FromEmail,
    string ToEmail,
    string Subject,
    string? PlainTextBody,
    string? HtmlBody,
    DateTimeOffset CreatedAt);

/// <summary>
/// Sends one e-mail through one provider. Implementations make a single attempt; the outbox owns all retries.
/// </summary>
public interface IEmailProvider
{
    EmailProviderKind Kind { get; }

    /// <param name="email">Message to send.</param>
    /// <param name="sender">Validated configuration of the sender address.</param>
    /// <param name="beforeTransmission">Must be called once, immediately before the message is handed to the provider.</param>
    /// <param name="cancellationToken">Ends the attempt when its time limit is reached.</param>
    /// <returns>The provider's reference for the accepted message, for support requests.</returns>
    /// <exception cref="DeliveryException">Thrown for every failed attempt.</exception>
    Task<string?> SendAsync(
        OutgoingEmail email,
        SenderEmailConfiguration sender,
        Action beforeTransmission,
        CancellationToken cancellationToken);
}
