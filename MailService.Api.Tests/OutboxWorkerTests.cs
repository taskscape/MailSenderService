using System.Diagnostics.Metrics;
using MailService.Api.Configuration;
using MailService.Api.Infrastructure;
using MailService.Api.Outbox;
using MailService.Api.Services;
using MailService.Api.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MailService.Api.Tests;

public sealed class OutboxWorkerTests : IDisposable
{
    private readonly string directory = MailServiceApp.CreateTemporaryDirectory();
    private readonly ServiceProvider metrics = new ServiceCollection().AddMetrics().BuildServiceProvider();

    public void Dispose()
    {
        metrics.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }

    [Theory]
    [InlineData(false, DeliveryStatus.Queued)]
    [InlineData(true, DeliveryStatus.Unknown)]
    public async Task Shutdown_returns_a_message_to_the_queue_unless_it_is_being_transmitted(bool transmitting, DeliveryStatus expected)
    {
        var provider = new InterruptedProvider(transmitting);
        var (store, worker) = Create(provider);
        using var _ = worker;
        var id = store.Enqueue(new NewMessage(null, false, "a@b.test", ["to@x.test"], "Subject", "Text", null)).MessageId;

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        var delivery = Assert.Single(store.GetMessage(id)!.Deliveries);
        Assert.Equal(expected, delivery.Status);
    }

    [Fact]
    public async Task Paused_sender_does_not_use_up_attempts()
    {
        var provider = new UnavailableProvider();
        var (store, worker) = Create(provider);
        using var _ = worker;
        var ids = Enumerable.Range(0, 20)
            .Select(_ => store.Enqueue(new NewMessage(null, false, "a@b.test", ["to@x.test"], "Subject", "Text", null)).MessageId)
            .ToArray();

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        // Twenty messages would otherwise mean at least forty calls in this time.
        Assert.InRange(provider.Calls, 5, 15);
        var deliveries = ids.Select(id => store.GetMessage(id)!.Deliveries[0]).ToArray();
        Assert.All(deliveries, delivery => Assert.Equal(DeliveryStatus.Queued, delivery.Status));
        Assert.Equal(provider.Calls, deliveries.Sum(delivery => delivery.Attempts));
    }

    private (OutboxStore Store, OutboxWorker Worker) Create(IEmailProvider provider)
    {
        var data = DataDirectory.Resolve(directory, directory);
        var options = Options.Create(new MailServiceOptions { AttemptTimeoutSeconds = 2 });
        var store = new OutboxStore(data, options, TimeProvider.System);
        store.Initialize();
        var secrets = new SecretConfiguration
        {
            SenderByEmail = new Dictionary<string, SenderEmailConfiguration> { ["a@b.test"] = new() { Provider = EmailProviderKind.Smtp } }
        };
        var configuration = new ConfigurationStore(data, secrets);
        var telemetry = new MailTelemetry(metrics.GetRequiredService<IMeterFactory>(), store, NullLogger<MailTelemetry>.Instance);
        return (store, new OutboxWorker(store, configuration, [provider], telemetry, options, TimeProvider.System, NullLogger<OutboxWorker>.Instance));
    }

    /// <summary>
    /// Waits for cancellation and lets the raw exception escape, as code around a provider can do.
    /// </summary>
    private sealed class InterruptedProvider(bool transmitting) : IEmailProvider
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public EmailProviderKind Kind => EmailProviderKind.Smtp;

        public async Task<string?> SendAsync(OutgoingEmail email, SenderEmailConfiguration sender, Action beforeTransmission, CancellationToken cancellationToken)
        {
            if (transmitting)
            {
                beforeTransmission();
            }

            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return null;
        }
    }

    private sealed class UnavailableProvider : IEmailProvider
    {
        private int calls;

        public int Calls => calls;

        public EmailProviderKind Kind => EmailProviderKind.Smtp;

        public Task<string?> SendAsync(OutgoingEmail email, SenderEmailConfiguration sender, Action beforeTransmission, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            throw new DeliveryException(DeliveryFailureKind.Transient, "unavailable");
        }
    }
}
