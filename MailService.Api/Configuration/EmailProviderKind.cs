namespace MailService.Api.Configuration;

/// <summary>
/// E-mail providers that a sender can be mapped to in MAIL_SENDER_CONFIG_JSON.
/// </summary>
public enum EmailProviderKind
{
    Smtp = 1,
    AmazonSes = 2,

    /// <summary>
    /// Azure Communication Services Email. Microsoft retires the service on 30 September 2028.
    /// </summary>
    AzureEmailCommunicationService = 3
}
