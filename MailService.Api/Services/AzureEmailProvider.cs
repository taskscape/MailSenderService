using System.Globalization;
using System.Runtime.CompilerServices;
using Azure;
using Azure.Communication.Email;
using Azure.Core.Pipeline;
using MailService.Api.Configuration;

namespace MailService.Api.Services;

/// <summary>
/// Azure Communication Services Email. Deprecated: Microsoft retires the service on 30 September 2028.
/// </summary>
public sealed class AzureEmailProvider(ILogger<AzureEmailProvider> logger) : IEmailProvider
{
    // Few checks, because Azure limits status requests to a few hundred per hour.
    private static readonly TimeSpan[] StatusCheckDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6)];

    private static readonly HttpClientTransport SharedTransport = new(ProviderHttp.CreateClient());

    // Keyed by configuration object: a reload creates new objects, so changed credentials get a new client.
    private readonly ConditionalWeakTable<AzureEmailCommunicationServiceConfiguration, EmailClient> clients = [];

    public EmailProviderKind Kind => EmailProviderKind.AzureEmailCommunicationService;

    public async Task<string?> SendAsync(
        OutgoingEmail email,
        SenderEmailConfiguration sender,
        Action beforeTransmission,
        CancellationToken cancellationToken)
    {
        var message = new EmailMessage(
            email.FromEmail,
            new EmailRecipients([new EmailAddress(email.ToEmail)]),
            new EmailContent(email.Subject) { PlainText = email.PlainTextBody, Html = email.HtmlBody });

        EmailSendOperation operation;
        try
        {
            var client = clients.GetValue(sender.AzureEmailCommunicationService!, CreateClient);
            beforeTransmission();
            // The operation id is the same for every attempt, so Azure can recognise a repeated submission.
            operation = await client.SendAsync(WaitUntil.Started, message, email.DeliveryId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (Classify(ex) is { } failure)
        {
            throw failure;
        }

        await CheckResultAsync(operation, cancellationToken).ConfigureAwait(false);
        return operation.Id;
    }

    /// <summary>
    /// Looks for an early rejection. Azure has already accepted the message, so a failed status check never causes a resend.
    /// </summary>
    private async Task CheckResultAsync(EmailSendOperation operation, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var delay in StatusCheckDelays)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                try
                {
                    await operation.UpdateStatusAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (RequestFailedException ex) when (operation.HasCompleted)
                {
                    throw new DeliveryException(DeliveryFailureKind.Rejected, $"Azure {ex.ErrorCode}: {ex.Message}", ex);
                }
                catch (RequestFailedException ex)
                {
                    logger.LogDebug(ex, "Status check for Azure operation {OperationId} failed.", operation.Id);
                }

                if (operation.HasCompleted)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The attempt's time limit ended the checks; the message itself is accepted.
        }

        logger.LogInformation("Azure accepted operation {OperationId}, but its final status was not available yet.", operation.Id);
    }

    private static DeliveryException? Classify(Exception exception) => exception switch
    {
        // Status 0 means the SDK wrapped a network failure instead of an answer from Azure.
        RequestFailedException { Status: 0 } or OperationCanceledException or HttpRequestException or IOException =>
            ProviderHttp.ClassifyNoResponse(exception, "Azure"),

        RequestFailedException failed => new DeliveryException(
            ProviderHttp.IsTransientStatus(failed.Status) ? DeliveryFailureKind.Transient
                : failed.Status is 401 or 403 or 404 ? DeliveryFailureKind.ProviderConfiguration
                : DeliveryFailureKind.Rejected,
            $"Azure {failed.Status} {failed.ErrorCode}",
            exception,
            ReadRetryAfter(failed)),

        _ => null
    };

    private static TimeSpan? ReadRetryAfter(RequestFailedException exception) =>
        exception.GetRawResponse()?.Headers.TryGetValue("Retry-After", out var value) == true &&
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? TimeSpan.FromSeconds(seconds)
            : null;

    private static EmailClient CreateClient(AzureEmailCommunicationServiceConfiguration configuration)
    {
        var options = new EmailClientOptions { Transport = SharedTransport };
        // The outbox owns retries; SDK retries would multiply them.
        options.Retry.MaxRetries = 0;
        options.Retry.NetworkTimeout = Timeout.InfiniteTimeSpan;
        return new EmailClient(configuration.ConnectionString, options);
    }
}
