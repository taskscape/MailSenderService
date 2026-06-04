namespace MailService.Api.Contracts;

public sealed class SendEmailRequest
{
    /// <summary>
    /// API key required for authenticating send requests against the machine-local API key file before sender/provider resolution occurs.
    /// </summary>
    public string ApiKey { get; init; } = string.Empty;

    /// <summary>
    /// Sender address required from clients; the service validates this value against configured sender/provider mappings.
    /// </summary>
    public string FromEmail { get; init; } = string.Empty;

    /// <summary>
    /// Subject required by every configured provider implementation.
    /// </summary>
    public string Subject { get; init; } = string.Empty;

    /// <summary>
    /// Requested body delivery mode; must be PlainText, Html, or Both so payload validation is explicit.
    /// </summary>
    public string MessageType { get; init; } = string.Empty;

    /// <summary>
    /// Recipient addresses delivered through the provider selected for FromEmail.
    /// </summary>
    public IReadOnlyList<string> ToEmails { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Plain text body required when MessageType is PlainText or Both.
    /// </summary>
    public string? PlainTextBody { get; init; }

    /// <summary>
    /// HTML body required when MessageType is Html or Both.
    /// </summary>
    public string? HtmlBody { get; init; }
}
