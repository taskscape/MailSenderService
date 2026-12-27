namespace MailService.Api.Configuration;

public sealed class SmtpServerConfiguration
{
    /// <summary>
    /// SMTP host for this provider; it moved under the sender mapping so the sender address owns the provider choice.
    /// </summary>
    public string Host { get; init; } = string.Empty;

    /// <summary>
    /// SMTP port for this provider; validation rejects values outside 1-65535 to fail fast on unusable sender configuration.
    /// </summary>
    public int Port { get; init; } = 587;

    /// <summary>
    /// Controls TLS socket selection for SMTP; this stays configurable because SMTP providers differ by deployment.
    /// </summary>
    public bool EnableSsl { get; init; } = true;

    /// <summary>
    /// Optional SMTP username; empty values allow trusted-relay SMTP servers that do not require authentication.
    /// </summary>
    public string? Username { get; init; }

    /// <summary>
    /// Optional SMTP password paired with Username for providers that require authentication.
    /// </summary>
    public string? Password { get; init; }
}
