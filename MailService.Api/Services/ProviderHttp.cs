using System.Net.Sockets;

namespace MailService.Api.Services;

/// <summary>
/// HTTP behaviour shared by the cloud providers.
/// </summary>
internal static class ProviderHttp
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Creates a client that reports a connection timeout as a connection error. The built-in timeout raises the same
    /// exception as a slow answer, which would make a message that was never sent look like an unknown outcome.
    /// </summary>
    public static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectCallback = async (context, cancellationToken) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ConnectTimeout);
            try
            {
                await socket.ConnectAsync(context.DnsEndPoint, timeout.Token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                socket.Dispose();
                throw new SocketException((int)SocketError.TimedOut);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    })
    {
        // Each attempt already has a time limit.
        Timeout = Timeout.InfiniteTimeSpan
    };

    /// <summary>
    /// Classifies a call that ended without an answer from the provider.
    /// </summary>
    public static DeliveryException ClassifyNoResponse(Exception exception, string provider)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException
                {
                    HttpRequestError: HttpRequestError.ConnectionError
                        or HttpRequestError.NameResolutionError
                        or HttpRequestError.SecureConnectionError
                        or HttpRequestError.ProxyTunnelError
                })
            {
                return new DeliveryException(DeliveryFailureKind.Transient, $"{provider} could not be reached: {current.Message}", exception);
            }
        }

        return new DeliveryException(DeliveryFailureKind.OutcomeUnknown, $"The connection to {provider} was lost before it answered.", exception);
    }

    public static bool IsTransientStatus(int statusCode) => statusCode is 408 or 429 or >= 500;
}
