namespace MailService.Api.Outbox;

/// <summary>
/// A validated message ready to be stored. Every recipient receives a separate e-mail.
/// </summary>
public sealed record NewMessage(
    string? IdempotencyKey,
    bool RespondAsync,
    string FromEmail,
    IReadOnlyList<string> ToEmails,
    string Subject,
    string? PlainTextBody,
    string? HtmlBody);

public enum EnqueueOutcome
{
    Created,

    /// <summary>The idempotency key was used before with the same content.</summary>
    Replayed,

    /// <summary>The idempotency key was used before with different content.</summary>
    KeyReused,

    QueueFull
}

public sealed record EnqueueResult(EnqueueOutcome Outcome, Guid MessageId);

/// <summary>
/// One claimed delivery with everything a provider needs.
/// </summary>
/// <param name="DeliveryId">Stable across attempts; also used as Message-Id and Azure operation id.</param>
public sealed record ClaimedDelivery(
    Guid DeliveryId,
    Guid MessageId,
    bool RespondAsync,
    string FromEmail,
    string ToEmail,
    string Subject,
    string? PlainTextBody,
    string? HtmlBody,
    int Attempt,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt);

public sealed record DeliveryState(
    string ToEmail,
    DeliveryStatus Status,
    int Attempts,
    string? ErrorCode,
    string? ErrorDetail,
    string? ProviderMessageId,
    DateTimeOffset? NextAttemptAt);

public sealed record MessageState(Guid MessageId, DateTimeOffset CreatedAt, IReadOnlyList<DeliveryState> Deliveries)
{
    public bool IsFinal => Deliveries.All(delivery => delivery.Status.IsFinal());
}

public sealed record OutboxBacklog(long Pending, DateTimeOffset? OldestCreatedAt);
