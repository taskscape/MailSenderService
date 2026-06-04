namespace MailService.Api.Configuration;

/// <summary>
/// Amazon SES settings for a sender mapping.
/// </summary>
public sealed class AmazonSesConfiguration
{
    /// <summary>
    /// AWS region system name such as us-east-1; it is required because SES identities and endpoints are region-scoped.
    /// </summary>
    public string Region { get; init; } = string.Empty;

    /// <summary>
    /// Optional access key id; when omitted the AWS SDK credential chain is used so hosted workloads can rely on IAM roles.
    /// </summary>
    public string? AccessKeyId { get; init; }

    /// <summary>
    /// Optional secret access key paired with AccessKeyId; validation requires both values together to avoid half-configured credentials.
    /// </summary>
    public string? SecretAccessKey { get; init; }

    /// <summary>
    /// Optional session token for temporary AWS credentials, documented so short-lived deployment credentials can be configured.
    /// </summary>
    public string? SessionToken { get; init; }
}
