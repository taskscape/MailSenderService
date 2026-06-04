namespace MailService.Api.Configuration;

/// <summary>
/// Describes the one delivery provider assigned to a configured sender e-mail address.
/// </summary>
public sealed class SenderEmailConfiguration
{
    /// <summary>
    /// Provider discriminator; validation uses it to ensure the sender has exactly one matching provider configuration.
    /// </summary>
    public string Provider { get; init; } = string.Empty;

    /// <summary>
    /// Optional display name for providers that support sender display names while keeping the e-mail address as the map key.
    /// </summary>
    public string FromName { get; init; } = string.Empty;

    /// <summary>
    /// SMTP settings; must be the only provider block when Provider is Smtp.
    /// </summary>
    public SmtpServerConfiguration? Smtp { get; init; }

    /// <summary>
    /// Amazon SES settings; must be the only provider block when Provider is AmazonSes.
    /// </summary>
    public AmazonSesConfiguration? AmazonSes { get; init; }

    /// <summary>
    /// Azure Email Communication Service settings; must be the only provider block when Provider is AzureEmailCommunicationService.
    /// </summary>
    public AzureEmailCommunicationServiceConfiguration? AzureEmailCommunicationService { get; init; }
}
