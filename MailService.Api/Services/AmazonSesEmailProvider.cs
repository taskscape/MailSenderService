using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Amazon;
using Amazon.Runtime;
using Amazon.SimpleEmailV2;
using Amazon.SimpleEmailV2.Model;
using MailService.Api.Configuration;
using MimeKit;

namespace MailService.Api.Services;

public sealed class AmazonSesEmailProvider : IEmailProvider
{
    private const string Utf8 = "UTF-8";

    private static readonly HttpClientFactory SharedHttpClientFactory = new SharedClientFactory();

    // Keyed by configuration object: a reload creates new objects, so changed credentials get a new client.
    private readonly ConditionalWeakTable<AmazonSesConfiguration, AmazonSimpleEmailServiceV2Client> clients = [];

    public EmailProviderKind Kind => EmailProviderKind.AmazonSes;

    public async Task<string?> SendAsync(
        OutgoingEmail email,
        SenderEmailConfiguration sender,
        Action beforeTransmission,
        CancellationToken cancellationToken)
    {
        var request = new SendEmailRequest
        {
            FromEmailAddress = FormatSender(sender.FromName, email.FromEmail),
            Destination = new Destination { ToAddresses = [email.ToEmail] },
            Content = new EmailContent
            {
                Simple = new Message
                {
                    Subject = new Content { Charset = Utf8, Data = email.Subject },
                    Body = new Body
                    {
                        Text = CreateContent(email.PlainTextBody),
                        Html = CreateContent(email.HtmlBody)
                    }
                }
            }
        };

        try
        {
            var client = clients.GetValue(sender.AmazonSes!, CreateClient);
            beforeTransmission();
            var response = await client.SendEmailAsync(request, cancellationToken).ConfigureAwait(false);
            return response.MessageId;
        }
        catch (Exception ex) when (Classify(ex) is { } failure)
        {
            throw failure;
        }
    }

    internal static string FormatSender(string fromName, string fromEmail) =>
        string.IsNullOrWhiteSpace(fromName)
            ? fromEmail
            : new MailboxAddress(Encoding.UTF8, fromName, fromEmail).ToString(encode: true);

    private static DeliveryException? Classify(Exception exception) => exception switch
    {
        // Status 0 means the SDK wrapped a network failure instead of an answer from SES.
        AmazonServiceException { StatusCode: 0 } or HttpRequestException or IOException or TimeoutException or OperationCanceledException =>
            ProviderHttp.ClassifyNoResponse(exception, "Amazon SES"),

        AmazonServiceException service => new DeliveryException(
            ClassifyAnswer(service),
            $"Amazon SES {(int)service.StatusCode} {service.ErrorCode}: {service.Message}",
            exception),

        AmazonClientException => new DeliveryException(
            DeliveryFailureKind.ProviderConfiguration,
            $"The Amazon SES client could not be used: {exception.Message}",
            exception),

        _ => null
    };

    private static DeliveryFailureKind ClassifyAnswer(AmazonServiceException exception)
    {
        if (ProviderHttp.IsTransientStatus((int)exception.StatusCode) ||
            exception is TooManyRequestsException or LimitExceededException ||
            exception.ErrorCode?.Contains("Throttl", StringComparison.OrdinalIgnoreCase) == true)
        {
            return DeliveryFailureKind.Transient;
        }

        return exception is MailFromDomainNotVerifiedException or AccountSuspendedException or SendingPausedException or NotFoundException ||
            exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? DeliveryFailureKind.ProviderConfiguration
                : DeliveryFailureKind.Rejected;
    }

    private static AmazonSimpleEmailServiceV2Client CreateClient(AmazonSesConfiguration configuration)
    {
        var clientConfiguration = new AmazonSimpleEmailServiceV2Config
        {
            RegionEndpoint = RegionEndpoint.GetBySystemName(configuration.Region),
            // The outbox owns retries; SDK retries would multiply them and could repeat an accepted message.
            MaxErrorRetry = 0,
            HttpClientFactory = SharedHttpClientFactory
        };

        if (string.IsNullOrWhiteSpace(configuration.AccessKeyId))
        {
            // Omitted credentials select the AWS default chain, for example an IAM role.
            return new AmazonSimpleEmailServiceV2Client(clientConfiguration);
        }

        AWSCredentials credentials = string.IsNullOrWhiteSpace(configuration.SessionToken)
            ? new BasicAWSCredentials(configuration.AccessKeyId, configuration.SecretAccessKey)
            : new SessionAWSCredentials(configuration.AccessKeyId, configuration.SecretAccessKey, configuration.SessionToken);
        return new AmazonSimpleEmailServiceV2Client(credentials, clientConfiguration);
    }

    private static Content? CreateContent(string? data) =>
        string.IsNullOrWhiteSpace(data) ? null : new Content { Charset = Utf8, Data = data };

    private sealed class SharedClientFactory : HttpClientFactory
    {
        private readonly HttpClient client = ProviderHttp.CreateClient();

        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => client;

        public override bool DisposeHttpClientsAfterUse(IClientConfig clientConfig) => false;

        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;
    }
}
