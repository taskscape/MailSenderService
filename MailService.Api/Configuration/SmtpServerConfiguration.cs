namespace MailService.Api.Configuration;

public sealed class SmtpServerConfiguration
{
    public string Host { get; init; } = string.Empty;

    public int Port { get; init; } = 587;

    public bool EnableSsl { get; init; } = true;

    public string? Username { get; init; }

    public string? Password { get; init; }

    public string FromName { get; init; } = string.Empty;

    public string FromEmail { get; init; } = string.Empty;
}
