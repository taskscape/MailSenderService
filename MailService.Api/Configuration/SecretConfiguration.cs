namespace MailService.Api.Configuration;

public sealed class SecretConfiguration
{
    public string ApiKey { get; init; } = string.Empty;

    public IReadOnlyDictionary<string, SmtpServerConfiguration> SmtpByFromEmail { get; init; } =
        new Dictionary<string, SmtpServerConfiguration>(StringComparer.OrdinalIgnoreCase);
}
