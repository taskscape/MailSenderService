namespace MailService.Api.Contracts;

public sealed class SendEmailRequest
{
    /// <summary>
    /// Older way to send the API key. New clients use the X-Api-Key header.
    /// </summary>
    public string? ApiKey { get; init; }

    /// <summary>
    /// Sender address; must be configured on the server.
    /// </summary>
    public string? FromEmail { get; init; }

    /// <summary>
    /// Subject line.
    /// </summary>
    public string? Subject { get; init; }

    /// <summary>
    /// PlainText, Html or Both.
    /// </summary>
    public string? MessageType { get; init; }

    /// <summary>
    /// Recipient addresses. Every recipient receives a separate e-mail and does not see the others.
    /// </summary>
    public IReadOnlyList<string?>? ToEmails { get; init; }

    /// <summary>
    /// Plain text body, required when MessageType is PlainText or Both.
    /// </summary>
    public string? PlainTextBody { get; init; }

    /// <summary>
    /// HTML body, required when MessageType is Html or Both.
    /// </summary>
    public string? HtmlBody { get; init; }
}
