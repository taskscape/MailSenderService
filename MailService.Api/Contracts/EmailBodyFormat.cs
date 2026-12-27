namespace MailService.Api.Contracts;

/// <summary>
/// Accepted values of the "messageType" request field: which body parts are delivered.
/// </summary>
public enum EmailBodyFormat
{
    PlainText,
    Html,
    Both
}
