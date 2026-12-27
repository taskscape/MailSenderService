using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MailService.Api.Tests.Support;

public enum SmtpBehavior
{
    Accept,

    /// <summary>Accepts the connection and never answers.</summary>
    Hang,

    /// <summary>Closes the connection after EHLO, before any message is transmitted.</summary>
    DropBeforeMessage,

    /// <summary>Receives the whole message and closes the connection without confirming it.</summary>
    DropAfterMessage,

    /// <summary>Confirms the message only after a second.</summary>
    ConfirmSlowly,

    /// <summary>Answers the message with a temporary 451 error.</summary>
    TemporaryError,

    RejectLogin
}

/// <summary>
/// Minimal SMTP server that records messages and can fail at a chosen point.
/// </summary>
public sealed class FakeSmtpServer : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentQueue<SmtpBehavior> nextBehaviors = new();
    private readonly Task acceptLoop;
    private int connections;

    public FakeSmtpServer(int port = 0)
    {
        listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        acceptLoop = AcceptAsync();
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    public int Connections => connections;

    /// <summary>Behaviour once the queued behaviours are used up.</summary>
    public SmtpBehavior Behavior { get; set; } = SmtpBehavior.Accept;

    public ConcurrentQueue<string> Messages { get; } = new();

    public void Next(params SmtpBehavior[] behaviors)
    {
        foreach (var behavior in behaviors)
        {
            nextBehaviors.Enqueue(behavior);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        listener.Stop();
        await acceptLoop;
        stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(stop.Token);
                Interlocked.Increment(ref connections);
                _ = ServeAsync(client, nextBehaviors.TryDequeue(out var behavior) ? behavior : Behavior);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Stopped.
        }
    }

    private async Task ServeAsync(TcpClient client, SmtpBehavior behavior)
    {
        using var _ = client;
        try
        {
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };

            if (behavior == SmtpBehavior.Hang)
            {
                await Task.Delay(Timeout.Infinite, stop.Token);
            }

            await writer.WriteLineAsync("220 fake");
            while (await reader.ReadLineAsync(stop.Token) is { } line)
            {
                var command = line.Split(' ', 2)[0].ToUpperInvariant();
                switch (command)
                {
                    case "EHLO":
                        await writer.WriteLineAsync("250-fake");
                        await writer.WriteLineAsync("250 AUTH PLAIN");
                        if (behavior == SmtpBehavior.DropBeforeMessage)
                        {
                            return;
                        }

                        break;
                    case "AUTH":
                        await writer.WriteLineAsync(behavior == SmtpBehavior.RejectLogin ? "535 5.7.8 Bad credentials" : "235 ok");
                        break;
                    case "RCPT":
                        await writer.WriteLineAsync(line.Contains("unknown@", StringComparison.Ordinal) ? "550 5.1.1 No such user" : "250 ok");
                        break;
                    case "DATA":
                        await writer.WriteLineAsync("354 go");
                        var message = new StringBuilder();
                        while (await reader.ReadLineAsync(stop.Token) is { } dataLine && dataLine != ".")
                        {
                            message.AppendLine(dataLine);
                        }

                        if (behavior == SmtpBehavior.TemporaryError)
                        {
                            await writer.WriteLineAsync("451 4.3.0 Try again later");
                            break;
                        }

                        Messages.Enqueue(message.ToString());
                        if (behavior == SmtpBehavior.DropAfterMessage)
                        {
                            return;
                        }

                        if (behavior == SmtpBehavior.ConfirmSlowly)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(1), stop.Token);
                        }

                        await writer.WriteLineAsync($"250 2.0.0 queued as FAKE{Messages.Count}");
                        break;
                    case "QUIT":
                        await writer.WriteLineAsync("221 bye");
                        return;
                    default:
                        await writer.WriteLineAsync("250 ok");
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The client left or the test ended.
        }
    }
}
