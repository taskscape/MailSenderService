using MailService.Api.Configuration;
using MailService.Api.Contracts;
using MailService.Api.Infrastructure;
using MailService.Api.Outbox;
using Microsoft.Extensions.Options;

namespace MailService.Api.Endpoints;

public sealed record ValidationProblem(int StatusCode, string Code, string Detail);

/// <summary>
/// Checks a send request and normalizes it into a storable message.
/// </summary>
public sealed class SendEmailRequestValidator(ConfigurationStore configuration, IOptions<MailServiceOptions> options)
{
    public const int MaxIdempotencyKeyLength = 200;

    public (NewMessage? Message, ValidationProblem? Problem) Validate(
        SendEmailRequest request,
        string? idempotencyKey,
        bool respondAsync)
    {
        if (idempotencyKey is not null && (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > MaxIdempotencyKeyLength))
        {
            return Invalid("invalid_idempotency_key", $"The Idempotency-Key header must have between 1 and {MaxIdempotencyKeyLength} characters.");
        }

        if (string.IsNullOrWhiteSpace(request.FromEmail))
        {
            return Invalid("from_email_required", "Field 'fromEmail' is required.");
        }

        var fromEmail = request.FromEmail.Trim();
        if (!configuration.Secrets.SenderByEmail.ContainsKey(fromEmail))
        {
            return Invalid("unknown_sender", "No sender configuration found for the supplied fromEmail.");
        }

        if (request.ToEmails is null || request.ToEmails.Count == 0 || request.ToEmails.Any(string.IsNullOrWhiteSpace))
        {
            return Invalid("to_emails_required", "Field 'toEmails' must contain at least one valid e-mail.");
        }

        string[] toEmails = [.. request.ToEmails.Select(toEmail => toEmail!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)];
        if (!toEmails.All(EmailAddressValidator.IsValid))
        {
            return Invalid("invalid_to_email", "Field 'toEmails' contains an invalid e-mail address.");
        }

        if (toEmails.Length > options.Value.MaxRecipients)
        {
            return Invalid("too_many_recipients", $"Field 'toEmails' may contain at most {options.Value.MaxRecipients} different addresses.");
        }

        if (string.IsNullOrWhiteSpace(request.Subject))
        {
            return Invalid("subject_required", "Field 'subject' is required.");
        }

        if (string.IsNullOrWhiteSpace(request.MessageType))
        {
            return Invalid("message_type_required", "Field 'messageType' is required. Supported values: PlainText, Html, Both.");
        }

        if (!TryParseFormat(request.MessageType.Trim(), out var format))
        {
            return Invalid("invalid_message_type", "Field 'messageType' must be one of: PlainText, Html, Both.");
        }

        var needsPlainText = format is EmailBodyFormat.PlainText or EmailBodyFormat.Both;
        if (needsPlainText && string.IsNullOrWhiteSpace(request.PlainTextBody))
        {
            return Invalid("plain_text_body_required", "Field 'plainTextBody' is required when 'messageType' is PlainText or Both.");
        }

        var needsHtml = format is EmailBodyFormat.Html or EmailBodyFormat.Both;
        if (needsHtml && string.IsNullOrWhiteSpace(request.HtmlBody))
        {
            return Invalid("html_body_required", "Field 'htmlBody' is required when 'messageType' is Html or Both.");
        }

        // Body parts that were not requested are dropped, so exactly the chosen format is delivered.
        return (new NewMessage(
            idempotencyKey,
            respondAsync,
            fromEmail,
            toEmails,
            request.Subject,
            needsPlainText ? request.PlainTextBody : null,
            needsHtml ? request.HtmlBody : null), null);
    }

    // Enum.TryParse alone would also accept numbers such as "1".
    private static bool TryParseFormat(string value, out EmailBodyFormat format) =>
        Enum.TryParse(value, ignoreCase: true, out format) &&
        string.Equals(format.ToString(), value, StringComparison.OrdinalIgnoreCase);

    private static (NewMessage?, ValidationProblem) Invalid(string code, string detail) =>
        (null, new ValidationProblem(StatusCodes.Status400BadRequest, code, detail));
}
