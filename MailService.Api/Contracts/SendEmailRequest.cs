namespace MailService.Api.Contracts;

public sealed class SendEmailRequest
{
    public string ApiKey { get; init; } = string.Empty;

    public string FromEmail { get; init; } = string.Empty;

    public string Subject { get; init; } = string.Empty;

    public IReadOnlyList<string> ToEmails { get; init; } = Array.Empty<string>();

    public string? PlainTextBody { get; init; }

    public string? HtmlBody { get; init; }
}
