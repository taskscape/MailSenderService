namespace MailService.Api.Services;

public enum DeliveryFailureKind
{
    /// <summary>The message was definitely not accepted and a later attempt may succeed.</summary>
    Transient,

    /// <summary>The provider refused the recipient or the message; repeating it cannot help.</summary>
    Rejected,

    /// <summary>Credentials, sender identity or provider settings are wrong; an operator has to act.</summary>
    ProviderConfiguration,

    /// <summary>The message may have been accepted. It must not be repeated automatically.</summary>
    OutcomeUnknown
}

/// <summary>
/// The only exception providers throw for a failed delivery, so callers never depend on a provider SDK.
/// </summary>
public sealed class DeliveryException(DeliveryFailureKind kind, string message, Exception? innerException = null, TimeSpan? retryAfter = null)
    : Exception(message, innerException)
{
    public DeliveryFailureKind Kind { get; } = kind;

    /// <summary>
    /// Earliest useful time for the next attempt, when the provider supplied one.
    /// </summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;

    public string Code => Kind switch
    {
        DeliveryFailureKind.Transient => "provider_unavailable",
        DeliveryFailureKind.Rejected => "rejected",
        DeliveryFailureKind.ProviderConfiguration => "provider_configuration",
        _ => "outcome_unknown"
    };
}
