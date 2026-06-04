namespace MailService.Api.Contracts;

/// <summary>
/// Request discriminator values for selecting which body parts should be delivered.
/// </summary>
public static class EmailMessageTypes
{
    // Reason: string constants keep the HTTP contract readable while avoiding duplicated literals in validation logic.
    public const string PlainText = "PlainText";
    public const string Html = "Html";
    public const string Both = "Both";

    /// <summary>
    /// Checks whether the requested message type can be delivered by the service.
    /// </summary>
    /// <param name="messageType">Message type supplied by the caller.</param>
    /// <returns>True when the message type is one of the supported values.</returns>
    public static bool IsKnown(string messageType) =>
        string.Equals(messageType, PlainText, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(messageType, Html, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(messageType, Both, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Indicates whether the selected message type requires a plain text body.
    /// </summary>
    /// <param name="messageType">Validated message type supplied by the caller.</param>
    /// <returns>True when plain text content must be present.</returns>
    public static bool RequiresPlainText(string messageType) =>
        string.Equals(messageType, PlainText, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(messageType, Both, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Indicates whether the selected message type requires an HTML body.
    /// </summary>
    /// <param name="messageType">Validated message type supplied by the caller.</param>
    /// <returns>True when HTML content must be present.</returns>
    public static bool RequiresHtml(string messageType) =>
        string.Equals(messageType, Html, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(messageType, Both, StringComparison.OrdinalIgnoreCase);
}
