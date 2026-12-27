namespace MailService.Api.Outbox;

/// <summary>
/// State of one message for one recipient. Names are stored in the database and returned by the API.
/// </summary>
public enum DeliveryStatus
{
    /// <summary>Waiting for its first or next attempt.</summary>
    Queued,

    /// <summary>Claimed by a worker; nothing has been handed to the provider yet.</summary>
    Sending,

    /// <summary>The provider may have received the message; repeating it could create a duplicate.</summary>
    Transmitting,

    /// <summary>Accepted by the provider.</summary>
    Sent,

    /// <summary>Permanently rejected.</summary>
    Failed,

    /// <summary>The connection was lost while transmitting, so the message may or may not have been sent.</summary>
    Unknown,

    /// <summary>Temporary failures lasted longer than the retry window.</summary>
    Expired
}

public static class DeliveryStatusExtensions
{
    public static bool IsFinal(this DeliveryStatus status) =>
        status is DeliveryStatus.Sent or DeliveryStatus.Failed or DeliveryStatus.Unknown or DeliveryStatus.Expired;
}
