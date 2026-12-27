using System.ComponentModel.DataAnnotations;

namespace MailService.Api.Configuration;

/// <summary>
/// Operational settings from the "MailService" section of appsettings.json or MailService__* environment variables.
/// </summary>
public sealed class MailServiceOptions : IValidatableObject
{
    public const string SectionName = "MailService";

    /// <summary>
    /// Folder for .env, the outbox database and logs. Defaults to the application folder.
    /// </summary>
    public string? DataDirectory { get; init; }

    /// <summary>
    /// Rejects API calls over plain HTTP, because they would expose the API key and message contents.
    /// </summary>
    public bool RequireHttps { get; init; } = true;

    /// <summary>
    /// IP addresses of reverse proxies whose X-Forwarded-For and X-Forwarded-Proto headers are trusted.
    /// </summary>
    public IReadOnlyList<string> TrustedProxies { get; init; } = [];

    /// <summary>
    /// Accepts the older "apiKey" body field. Turn off once every application sends the X-Api-Key header.
    /// </summary>
    public bool AllowApiKeyInBody { get; init; } = true;

    [Range(1024, 100 * 1024 * 1024)]
    public long MaxRequestBodyBytes { get; init; } = 10 * 1024 * 1024;

    [Range(1, 1000)]
    public int MaxRecipients { get; init; } = 50;

    [Range(1, 1_000_000)]
    public int MaxRecipientsPerMinute { get; init; } = 600;

    [Range(1, 1_000_000)]
    public int MaxFailedLoginsPerAddressPerMinute { get; init; } = 20;

    /// <summary>
    /// How long a caller waits for the final result before receiving 202 while delivery continues in the background.
    /// </summary>
    [Range(1, 300)]
    public int SynchronousWaitSeconds { get; init; } = 25;

    /// <summary>
    /// Upper limit for one delivery attempt, from connecting to the provider's final answer.
    /// </summary>
    [Range(1, 600)]
    public int AttemptTimeoutSeconds { get; init; } = 60;

    [Range(1, 100)]
    public int MaxConcurrentDeliveries { get; init; } = 8;

    [Range(1, 10_000_000)]
    public int MaxPendingDeliveries { get; init; } = 10_000;

    /// <summary>
    /// How long temporary failures are retried before a delivery is given up.
    /// </summary>
    [Range(1, 24 * 14)]
    public int RetryWindowHours { get; init; } = 24;

    /// <summary>
    /// How long results and idempotency keys are kept after delivery ends. Message bodies are removed immediately.
    /// </summary>
    [Range(24, 24 * 365)]
    public int RetentionHours { get; init; } = 72;

    public TimeSpan AttemptTimeout => TimeSpan.FromSeconds(AttemptTimeoutSeconds);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (MaxRecipientsPerMinute < MaxRecipients)
        {
            yield return new ValidationResult(
                $"{nameof(MaxRecipientsPerMinute)} must be at least {nameof(MaxRecipients)}, otherwise the largest allowed request could never be sent.");
        }

        foreach (var proxy in TrustedProxies.Where(proxy => !System.Net.IPAddress.TryParse(proxy, out _)))
        {
            yield return new ValidationResult($"{nameof(TrustedProxies)} contains '{proxy}', which is not an IP address.");
        }
    }
}
