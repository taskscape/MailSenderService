namespace MailService.Api.Configuration;

/// <summary>
/// Provider discriminator values accepted by MAIL_SENDER_CONFIG_JSON.
/// </summary>
public static class EmailProviderNames
{
    // Reason: string constants keep the .env JSON readable while avoiding typo-prone literals across validation and delivery code.
    public const string Smtp = "Smtp";
    public const string AmazonSes = "AmazonSes";
    public const string AzureEmailCommunicationService = "AzureEmailCommunicationService";

    /// <summary>
    /// Checks whether a provider discriminator can be routed by the current service implementation.
    /// </summary>
    public static bool IsKnown(string provider) =>
        string.Equals(provider, Smtp, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(provider, AmazonSes, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(provider, AzureEmailCommunicationService, StringComparison.OrdinalIgnoreCase);
}
