using System.Net;
using System.Net.Sockets;
using Amazon;
using Amazon.Runtime;
using Amazon.SimpleEmailV2;
using Azure;
using Azure.Communication.Email;
using MailKit.Net.Smtp;
using MailKit.Security;
using MailService.Api.Configuration;
using MimeKit;
using Polly;
using Polly.Retry;
using AwsContent = Amazon.SimpleEmailV2.Model.Content;
using AwsDestination = Amazon.SimpleEmailV2.Model.Destination;
using AwsEmailBody = Amazon.SimpleEmailV2.Model.Body;
using AwsEmailContent = Amazon.SimpleEmailV2.Model.EmailContent;
using AwsEmailMessage = Amazon.SimpleEmailV2.Model.Message;
using AwsSendEmailRequest = Amazon.SimpleEmailV2.Model.SendEmailRequest;

namespace MailService.Api.Services;

public sealed class EmailSenderService
{
    private const int MaxRetryAttempts = 3;

    private readonly ILogger<EmailSenderService> logger;
    private readonly ResiliencePipeline amazonSesRetryPipeline;
    private readonly ResiliencePipeline azureEmailCommunicationServiceRetryPipeline;
    private readonly ResiliencePipeline smtpRetryPipeline;

    public EmailSenderService(ILogger<EmailSenderService> logger)
    {
        this.logger = logger;

        // Reason: each external provider has its own named Polly pipeline so retry logs identify the failing dependency clearly.
        smtpRetryPipeline = CreateProviderRetryPipeline(logger, EmailProviderNames.Smtp);
        amazonSesRetryPipeline = CreateProviderRetryPipeline(logger, EmailProviderNames.AmazonSes);
        azureEmailCommunicationServiceRetryPipeline =
            CreateProviderRetryPipeline(logger, EmailProviderNames.AzureEmailCommunicationService);
    }

    /// <summary>
    /// Sends an e-mail through the provider configured for the supplied sender address.
    /// </summary>
    /// <param name="senderEmail">Sender address already validated against configuration.</param>
    /// <param name="senderConfiguration">Provider configuration paired with the sender address.</param>
    /// <param name="toEmails">One or more recipient e-mail addresses.</param>
    /// <param name="subject">E-mail subject.</param>
    /// <param name="plainTextBody">Optional plain text body.</param>
    /// <param name="htmlBody">Optional HTML body.</param>
    /// <param name="cancellationToken">Request cancellation token propagated to provider SDK calls.</param>
    public async Task SendAsync(
        string senderEmail,
        SenderEmailConfiguration senderConfiguration,
        IReadOnlyList<string> toEmails,
        string subject,
        string? plainTextBody,
        string? htmlBody,
        CancellationToken cancellationToken)
    {
        try
        {
            // Reason: delivery is selected only after sender configuration validation, so callers cannot choose a provider directly.
            if (string.Equals(senderConfiguration.Provider, EmailProviderNames.Smtp, StringComparison.OrdinalIgnoreCase))
            {
                await SendWithSmtpAsync(
                    senderEmail,
                    senderConfiguration,
                    senderConfiguration.Smtp!,
                    toEmails,
                    subject,
                    plainTextBody,
                    htmlBody,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            if (string.Equals(senderConfiguration.Provider, EmailProviderNames.AmazonSes, StringComparison.OrdinalIgnoreCase))
            {
                await SendWithAmazonSesAsync(
                    senderEmail,
                    senderConfiguration.AmazonSes!,
                    toEmails,
                    subject,
                    plainTextBody,
                    htmlBody,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            if (string.Equals(senderConfiguration.Provider, EmailProviderNames.AzureEmailCommunicationService, StringComparison.OrdinalIgnoreCase))
            {
                await SendWithAzureEmailCommunicationServiceAsync(
                    senderEmail,
                    senderConfiguration.AzureEmailCommunicationService!,
                    toEmails,
                    subject,
                    plainTextBody,
                    htmlBody,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            throw new InvalidOperationException($"Unsupported e-mail provider '{senderConfiguration.Provider}' for sender '{senderEmail}'.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Mail send request was cancelled for sender {Sender}.", senderEmail);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Mail send failed after retry handling for sender {Sender} and provider {Provider}.",
                senderEmail,
                senderConfiguration.Provider);
            throw;
        }
    }

    /// <summary>
    /// Sends an e-mail using the SMTP provider implementation.
    /// </summary>
    private async Task SendWithSmtpAsync(
        string senderEmail,
        SenderEmailConfiguration senderConfiguration,
        SmtpServerConfiguration smtp,
        IReadOnlyList<string> toEmails,
        string subject,
        string? plainTextBody,
        string? htmlBody,
        CancellationToken cancellationToken)
    {
        await smtpRetryPipeline.ExecuteAsync(async token =>
        {
            var message = new MimeMessage();
            message.From.Add(new MailboxAddress(senderConfiguration.FromName, senderEmail));

            foreach (var toEmail in toEmails)
            {
                message.To.Add(new MailboxAddress(string.Empty, toEmail));
            }

            message.Subject = subject;
            message.Body = new BodyBuilder
            {
                TextBody = plainTextBody,
                HtmlBody = htmlBody
            }.ToMessageBody();

            using var client = new SmtpClient();

            // Reason: preserve existing support for SMTP environments that use self-signed certificates.
            client.ServerCertificateValidationCallback = (_, _, _, _) => true;

            try
            {
                var socketOptions = smtp.EnableSsl ? SecureSocketOptions.Auto : SecureSocketOptions.None;
                await client.ConnectAsync(smtp.Host, smtp.Port, socketOptions, token).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(smtp.Username))
                {
                    await client.AuthenticateAsync(smtp.Username, smtp.Password ?? string.Empty, token).ConfigureAwait(false);
                }

                await client.SendAsync(message, token).ConfigureAwait(false);
            }
            finally
            {
                await DisconnectSmtpClientAsync(client, senderEmail, token).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);

        logger.LogInformation(
            "Mail sent from {From} to {RecipientCount} recipients using {Provider}.",
            senderEmail,
            toEmails.Count,
            EmailProviderNames.Smtp);
    }

    /// <summary>
    /// Sends an e-mail using Amazon Simple Email Service.
    /// </summary>
    private async Task SendWithAmazonSesAsync(
        string senderEmail,
        AmazonSesConfiguration amazonSes,
        IReadOnlyList<string> toEmails,
        string subject,
        string? plainTextBody,
        string? htmlBody,
        CancellationToken cancellationToken)
    {
        await amazonSesRetryPipeline.ExecuteAsync(async token =>
        {
            using var client = CreateAmazonSesClient(amazonSes);
            var body = new AwsEmailBody();

            // Reason: SES expects body parts to be expressed separately, matching the API contract's plain text and HTML fields.
            if (!string.IsNullOrWhiteSpace(plainTextBody))
            {
                body.Text = new AwsContent
                {
                    Charset = "UTF-8",
                    Data = plainTextBody
                };
            }

            if (!string.IsNullOrWhiteSpace(htmlBody))
            {
                body.Html = new AwsContent
                {
                    Charset = "UTF-8",
                    Data = htmlBody
                };
            }

            var request = new AwsSendEmailRequest
            {
                FromEmailAddress = senderEmail,
                Destination = new AwsDestination
                {
                    ToAddresses = [.. toEmails]
                },
                Content = new AwsEmailContent
                {
                    Simple = new AwsEmailMessage
                    {
                        Subject = new AwsContent
                        {
                            Charset = "UTF-8",
                            Data = subject
                        },
                        Body = body
                    }
                }
            };

            await client.SendEmailAsync(request, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        logger.LogInformation(
            "Mail sent from {From} to {RecipientCount} recipients using {Provider}.",
            senderEmail,
            toEmails.Count,
            EmailProviderNames.AmazonSes);
    }

    /// <summary>
    /// Builds the Amazon SES client from either explicit credentials or the default AWS SDK credential chain.
    /// </summary>
    private static AmazonSimpleEmailServiceV2Client CreateAmazonSesClient(AmazonSesConfiguration amazonSes)
    {
        var clientConfiguration = new AmazonSimpleEmailServiceV2Config
        {
            RegionEndpoint = RegionEndpoint.GetBySystemName(amazonSes.Region)
        };

        // Reason: optional explicit credentials support local deployments, while omitted credentials keep IAM role-based hosting possible.
        if (!string.IsNullOrWhiteSpace(amazonSes.AccessKeyId))
        {
            return string.IsNullOrWhiteSpace(amazonSes.SessionToken)
                ? new AmazonSimpleEmailServiceV2Client(amazonSes.AccessKeyId, amazonSes.SecretAccessKey!, clientConfiguration)
                : new AmazonSimpleEmailServiceV2Client(
                    amazonSes.AccessKeyId,
                    amazonSes.SecretAccessKey!,
                    amazonSes.SessionToken,
                    clientConfiguration);
        }

        return new AmazonSimpleEmailServiceV2Client(clientConfiguration);
    }

    /// <summary>
    /// Sends an e-mail using Azure Email Communication Service.
    /// </summary>
    private async Task SendWithAzureEmailCommunicationServiceAsync(
        string senderEmail,
        AzureEmailCommunicationServiceConfiguration azureEmailCommunicationService,
        IReadOnlyList<string> toEmails,
        string subject,
        string? plainTextBody,
        string? htmlBody,
        CancellationToken cancellationToken)
    {
        var operationId = string.Empty;
        await azureEmailCommunicationServiceRetryPipeline.ExecuteAsync(async token =>
        {
            var emailClient = new EmailClient(azureEmailCommunicationService.ConnectionString);
            var emailContent = new EmailContent(subject)
            {
                PlainText = plainTextBody,
                Html = htmlBody
            };

            var emailRecipients = new EmailRecipients(toEmails.Select(toEmail => new EmailAddress(toEmail)));
            var emailMessage = new EmailMessage(senderEmail, emailRecipients, emailContent);

            var operation = await emailClient.SendAsync(WaitUntil.Completed, emailMessage, token).ConfigureAwait(false);
            operationId = operation.Id;
        }, cancellationToken).ConfigureAwait(false);

        logger.LogInformation(
            "Mail sent from {From} to {RecipientCount} recipients using {Provider}; operation id {OperationId}.",
            senderEmail,
            toEmails.Count,
            EmailProviderNames.AzureEmailCommunicationService,
            operationId);
    }

    /// <summary>
    /// Creates a Polly retry pipeline for transient external provider failures.
    /// </summary>
    /// <param name="logger">Logger used to record retry attempts.</param>
    /// <param name="providerName">Provider name included in retry logs.</param>
    /// <returns>A reusable retry pipeline.</returns>
    private static ResiliencePipeline CreateProviderRetryPipeline(ILogger logger, string providerName)
    {
        return new ResiliencePipelineBuilder()
            .AddRetry(new RetryStrategyOptions
            {
                ShouldHandle = new PredicateBuilder().Handle<Exception>(IsTransientSendException),
                MaxRetryAttempts = MaxRetryAttempts,
                Delay = TimeSpan.FromSeconds(1),
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                OnRetry = args =>
                {
                    logger.LogWarning(
                        args.Outcome.Exception,
                        "Transient {Provider} send failure. Retry attempt {Attempt}/{MaxAttempts} after {Delay}.",
                        providerName,
                        args.AttemptNumber + 1,
                        MaxRetryAttempts,
                        args.RetryDelay);

                    return default;
                }
            })
            .Build();
    }

    /// <summary>
    /// Determines whether a provider exception is likely transient and safe to retry.
    /// </summary>
    /// <param name="exception">Exception raised by an external provider.</param>
    /// <returns>True when the exception should be retried.</returns>
    private static bool IsTransientSendException(Exception exception)
    {
        if (exception is OperationCanceledException)
        {
            return false;
        }

        if (exception is TimeoutException or IOException or SocketException or HttpRequestException or SmtpProtocolException)
        {
            return true;
        }

        if (exception is SmtpCommandException smtpCommandException)
        {
            return IsTransientSmtpStatusCode(smtpCommandException.StatusCode);
        }

        if (exception is AmazonServiceException amazonServiceException)
        {
            return IsTransientHttpStatusCode(amazonServiceException.StatusCode) ||
                IsTransientAmazonErrorCode(amazonServiceException.ErrorCode);
        }

        if (exception is RequestFailedException requestFailedException)
        {
            return IsTransientHttpStatusCode(requestFailedException.Status);
        }

        // Reason: provider SDKs often wrap socket/HTTP failures, so inner exceptions are inspected without retrying arbitrary top-level failures.
        return exception.InnerException is not null && IsTransientSendException(exception.InnerException);
    }

    /// <summary>
    /// Determines whether an SMTP status code represents a transient 4xx provider failure.
    /// </summary>
    /// <param name="statusCode">SMTP status code returned by the server.</param>
    /// <returns>True when the status code is a transient SMTP failure.</returns>
    private static bool IsTransientSmtpStatusCode(SmtpStatusCode statusCode)
    {
        var numericStatusCode = (int)statusCode;
        return numericStatusCode >= 400 && numericStatusCode < 500;
    }

    /// <summary>
    /// Determines whether an HTTP status code should be retried for cloud provider SDKs.
    /// </summary>
    /// <param name="statusCode">HTTP status code.</param>
    /// <returns>True when the status code is a transient failure.</returns>
    private static bool IsTransientHttpStatusCode(HttpStatusCode statusCode) =>
        IsTransientHttpStatusCode((int)statusCode);

    /// <summary>
    /// Determines whether a numeric HTTP status code should be retried for cloud provider SDKs.
    /// </summary>
    /// <param name="statusCode">HTTP status code.</param>
    /// <returns>True when the status code is a transient failure.</returns>
    private static bool IsTransientHttpStatusCode(int statusCode) =>
        statusCode is (int)HttpStatusCode.RequestTimeout or 429 ||
        statusCode >= 500;

    /// <summary>
    /// Determines whether an AWS error code represents throttling or timeout behavior.
    /// </summary>
    /// <param name="errorCode">AWS error code.</param>
    /// <returns>True when the error code is retryable.</returns>
    private static bool IsTransientAmazonErrorCode(string? errorCode) =>
        !string.IsNullOrWhiteSpace(errorCode) &&
        (errorCode.Contains("Throttl", StringComparison.OrdinalIgnoreCase) ||
            errorCode.Contains("TooManyRequests", StringComparison.OrdinalIgnoreCase) ||
            errorCode.Contains("RequestTimeout", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Disconnects the SMTP client without allowing cleanup failures to trigger duplicate send retries.
    /// </summary>
    /// <param name="client">Connected SMTP client.</param>
    /// <param name="senderEmail">Sender address for diagnostic logging.</param>
    /// <param name="cancellationToken">Request cancellation token.</param>
    private async Task DisconnectSmtpClientAsync(SmtpClient client, string senderEmail, CancellationToken cancellationToken)
    {
        if (!client.IsConnected)
        {
            return;
        }

        try
        {
            await client.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "SMTP disconnect failed after send attempt for sender {Sender}.", senderEmail);
        }
    }
}
