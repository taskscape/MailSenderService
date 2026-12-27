using MailService.Api.Outbox;

namespace MailService.Api.Contracts;

/// <summary>
/// Result of a send request or status query.
/// </summary>
/// <param name="Message">Human-readable summary.</param>
/// <param name="Id">Message id for GET /api/mail/messages/{id}.</param>
/// <param name="Status">Sent, Pending, PartiallySent or NotSent.</param>
/// <param name="CreatedAt">When the service accepted the message.</param>
/// <param name="Recipients">Result for each recipient.</param>
public sealed record MessageResponse(
    string Message,
    Guid Id,
    string Status,
    DateTimeOffset CreatedAt,
    IReadOnlyList<RecipientResult> Recipients)
{
    public static MessageResponse From(MessageState state)
    {
        var sent = state.Deliveries.Count(delivery => delivery.Status == DeliveryStatus.Sent);
        var (status, message) = state.IsFinal switch
        {
            false => ("Pending", "Mail accepted; delivery continues in the background."),
            _ when sent == state.Deliveries.Count => ("Sent", "Mail sent successfully."),
            _ when sent > 0 => ("PartiallySent", "Mail was not sent to every recipient."),
            _ => ("NotSent", "Mail was not sent.")
        };

        return new MessageResponse(message, state.MessageId, status, state.CreatedAt, [.. state.Deliveries.Select(RecipientResult.From)]);
    }
}

/// <param name="Email">Recipient address.</param>
/// <param name="Status">Pending, Sent, Failed, Unknown or Expired.</param>
/// <param name="Code">Reason when the message was not sent, or the last temporary problem while it is pending.</param>
/// <param name="Detail">The provider's explanation, only for refused recipients or messages.</param>
/// <param name="ProviderReference">Reference to quote when asking the provider about this e-mail.</param>
/// <param name="Attempts">Number of delivery attempts so far.</param>
/// <param name="NextAttemptAt">Planned time of the next attempt.</param>
public sealed record RecipientResult(
    string Email,
    string Status,
    string? Code,
    string? Detail,
    string? ProviderReference,
    int Attempts,
    DateTimeOffset? NextAttemptAt)
{
    public static RecipientResult From(DeliveryState delivery) => new(
        delivery.ToEmail,
        delivery.Status.IsFinal() ? delivery.Status.ToString() : "Pending",
        delivery.ErrorCode,
        // Other details can reveal server names or account problems that are none of the caller's business.
        delivery.ErrorCode == "rejected" ? delivery.ErrorDetail : null,
        delivery.ProviderMessageId,
        delivery.Attempts,
        delivery.NextAttemptAt);
}
