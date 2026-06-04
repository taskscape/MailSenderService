namespace MailService.Api.Configuration;

/// <summary>
/// Azure Email Communication Service settings for a sender mapping.
/// </summary>
public sealed class AzureEmailCommunicationServiceConfiguration
{
    /// <summary>
    /// Azure Communication Services connection string; it is stored per sender so each address can route to its configured resource.
    /// </summary>
    public string ConnectionString { get; init; } = string.Empty;
}
