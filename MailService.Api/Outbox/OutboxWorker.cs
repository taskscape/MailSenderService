using System.Collections.Concurrent;
using System.Diagnostics;
using MailService.Api.Configuration;
using MailService.Api.Infrastructure;
using MailService.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Polly;
using Polly.CircuitBreaker;

namespace MailService.Api.Outbox;

/// <summary>
/// Sends queued messages. This is the only place in the service that decides whether a delivery is repeated.
/// </summary>
public sealed class OutboxWorker : BackgroundService
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StorageErrorDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CircuitBreakDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(15);
    private const int StorageAttempts = 5;

    private readonly ConcurrentDictionary<string, ResiliencePipeline> circuitBreakers = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim workAvailable = new(0);
    private readonly OutboxStore store;
    private readonly ConfigurationStore configuration;
    private readonly Dictionary<EmailProviderKind, IEmailProvider> providers;
    private readonly MailTelemetry telemetry;
    private readonly MailServiceOptions options;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<OutboxWorker> logger;

    public OutboxWorker(
        OutboxStore store,
        ConfigurationStore configuration,
        IEnumerable<IEmailProvider> providers,
        MailTelemetry telemetry,
        IOptions<MailServiceOptions> options,
        TimeProvider timeProvider,
        ILogger<OutboxWorker> logger)
    {
        this.store = store;
        this.configuration = configuration;
        this.providers = providers.ToDictionary(provider => provider.Kind);
        this.telemetry = telemetry;
        this.options = options.Value;
        this.timeProvider = timeProvider;
        this.logger = logger;
    }

    /// <summary>
    /// Starts sending a newly stored message without waiting for the next poll.
    /// </summary>
    public void Wake() => workAvailable.Release();

    public override void Dispose()
    {
        workAvailable.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Leaves the startup thread, because the database calls below are synchronous.
        await Task.Yield();

        using var slots = new SemaphoreSlim(options.MaxConcurrentDeliveries);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await slots.WaitAsync(stoppingToken).ConfigureAwait(false);
                var delay = TimeSpan.Zero;
                var started = false;
                try
                {
                    if (store.ClaimNext() is { } delivery)
                    {
                        started = true;
                        _ = Task.Run(() => ProcessAsync(delivery, slots, stoppingToken), CancellationToken.None);
                    }
                    else
                    {
                        delay = IdleDelay;
                    }
                }
                catch (Exception ex) when (ex is SqliteException or IOException)
                {
                    logger.LogError(ex, "The outbox could not be read. Trying again in {Delay}.", StorageErrorDelay);
                    delay = StorageErrorDelay;
                }
                finally
                {
                    if (!started)
                    {
                        slots.Release();
                    }
                }

                if (delay > TimeSpan.Zero)
                {
                    await workAvailable.WaitAsync(delay, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown; running deliveries are awaited below.
        }

        for (var slot = 0; slot < options.MaxConcurrentDeliveries; slot++)
        {
            await slots.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task ProcessAsync(ClaimedDelivery delivery, SemaphoreSlim slots, CancellationToken stoppingToken)
    {
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["MessageId"] = delivery.MessageId });
        using var activity = MailTelemetry.ActivitySource.StartActivity("mail.deliver");
        activity?.SetTag("mail.message_id", delivery.MessageId);
        try
        {
            await DeliverAsync(delivery, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The claim expires by itself, after which the delivery is either repeated or reported as unknown.
            logger.LogError(ex, "Delivery {DeliveryId} could not be processed.", delivery.DeliveryId);
        }
        finally
        {
            slots.Release();
        }
    }

    private async Task DeliverAsync(ClaimedDelivery delivery, CancellationToken stoppingToken)
    {
        if (!configuration.Secrets.SenderByEmail.TryGetValue(delivery.FromEmail, out var sender))
        {
            await HandleFailureAsync(
                delivery,
                "none",
                new DeliveryException(DeliveryFailureKind.ProviderConfiguration, $"Sender '{delivery.FromEmail}' is no longer configured.")).ConfigureAwait(false);
            return;
        }

        var provider = providers[sender.Provider!.Value];
        var providerName = provider.Kind.ToString();
        var transmitting = false;
        var startedAt = Stopwatch.GetTimestamp();

        using var attempt = new CancellationTokenSource(options.AttemptTimeout);
        // Shutdown ends attempts that have not reached the provider; a running transmission may finish.
        await using var shutdown = stoppingToken.Register(() =>
        {
            if (!Volatile.Read(ref transmitting))
            {
                attempt.Cancel();
            }
        }).ConfigureAwait(false);

        try
        {
            var email = new OutgoingEmail(
                delivery.DeliveryId,
                delivery.FromEmail,
                delivery.ToEmail,
                delivery.Subject,
                delivery.PlainTextBody,
                delivery.HtmlBody,
                delivery.CreatedAt);

            var providerMessageId = await GetCircuitBreaker(delivery.FromEmail).ExecuteAsync(
                async token => await provider.SendAsync(email, sender, BeforeTransmission, token).ConfigureAwait(false),
                attempt.Token).ConfigureAwait(false);

            var duration = Stopwatch.GetElapsedTime(startedAt);
            telemetry.RecordAttempt(providerName, "sent", duration);
            logger.LogInformation(
                "Mail sent from {From} using {Provider} on attempt {Attempt} in {DurationMs} ms; delivery {DeliveryId}, provider reference {ProviderMessageId}.",
                delivery.FromEmail,
                providerName,
                delivery.Attempt,
                (long)duration.TotalMilliseconds,
                delivery.DeliveryId,
                providerMessageId);
            await SaveAsync(() => store.Complete(delivery.DeliveryId, DeliveryStatus.Sent, null, null, providerMessageId)).ConfigureAwait(false);
        }
        catch (BrokenCircuitException ex)
        {
            // The provider was not contacted, so this does not count as an attempt and is not logged for every message.
            var failure = new DeliveryException(DeliveryFailureKind.Transient, "The provider is temporarily not used after repeated failures.", ex, ex.RetryAfter ?? CircuitBreakDuration);
            await RetryLaterAsync(delivery, failure, countAttempt: false).ConfigureAwait(false);
        }
        catch (Exception ex) when (
            stoppingToken.IsCancellationRequested &&
            (ex is DeliveryException { Kind: DeliveryFailureKind.Transient } || (ex is OperationCanceledException && !transmitting)))
        {
            // Shutdown interrupted the attempt before the provider received anything, so the next start repeats it.
            await SaveAsync(() => store.Reschedule(delivery.DeliveryId, timeProvider.GetUtcNow(), null, null, countAttempt: false)).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!transmitting)
        {
            // The time limit was reached outside the provider's own handling.
            telemetry.RecordAttempt(providerName, "provider_unavailable", Stopwatch.GetElapsedTime(startedAt));
            await HandleFailureAsync(delivery, providerName, new DeliveryException(DeliveryFailureKind.Transient, "The attempt reached its time limit.", ex)).ConfigureAwait(false);
        }
        catch (DeliveryException ex)
        {
            telemetry.RecordAttempt(providerName, ex.Code, Stopwatch.GetElapsedTime(startedAt));
            await HandleFailureAsync(delivery, providerName, ex).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (SqliteException or DeliveryClaimLostException))
        {
            // An exception no provider anticipated is a defect. If transmission had started, the outcome is not known.
            telemetry.RecordAttempt(providerName, "internal_error", Stopwatch.GetElapsedTime(startedAt));
            logger.LogError(ex, "Unexpected error while sending delivery {DeliveryId} using {Provider}.", delivery.DeliveryId, providerName);
            var (status, code) = transmitting ? (DeliveryStatus.Unknown, "outcome_unknown") : (DeliveryStatus.Failed, "internal_error");
            await SaveAsync(() => store.Complete(delivery.DeliveryId, status, code, "Unexpected error; see the service log.", null)).ConfigureAwait(false);
        }

        void BeforeTransmission()
        {
            store.MarkTransmitting(delivery.DeliveryId);
            Volatile.Write(ref transmitting, true);
        }
    }

    private async Task HandleFailureAsync(ClaimedDelivery delivery, string providerName, DeliveryException failure)
    {
        // A waiting caller gets a configuration error at once. For background messages it is retried like an outage,
        // so that an expired password does not lose mail that the caller believes is taken care of.
        var retry = failure.Kind == DeliveryFailureKind.Transient ||
            (failure.Kind == DeliveryFailureKind.ProviderConfiguration && delivery.RespondAsync);
        if (retry && await RetryLaterAsync(delivery, failure, countAttempt: true).ConfigureAwait(false))
        {
            return;
        }

        var status = retry ? DeliveryStatus.Expired
            : failure.Kind == DeliveryFailureKind.OutcomeUnknown ? DeliveryStatus.Unknown
            : DeliveryStatus.Failed;

        // A refused recipient is an everyday event; everything else needs an operator's attention.
        logger.Log(
            failure.Kind == DeliveryFailureKind.Rejected ? LogLevel.Warning : LogLevel.Error,
            failure,
            "Delivery {DeliveryId} from {From} using {Provider} ended as {Status} ({Code}) on attempt {Attempt}.",
            delivery.DeliveryId,
            delivery.FromEmail,
            providerName,
            status,
            failure.Code,
            delivery.Attempt);
        await SaveAsync(() => store.Complete(delivery.DeliveryId, status, failure.Code, failure.Message, null)).ConfigureAwait(false);
    }

    /// <returns>False when the next attempt would fall outside the retry window.</returns>
    private async Task<bool> RetryLaterAsync(ClaimedDelivery delivery, DeliveryException failure, bool countAttempt)
    {
        var delay = GetRetryDelay(delivery.Attempt);
        if (failure.RetryAfter > delay)
        {
            delay = failure.RetryAfter.Value;
        }

        var nextAttemptAt = timeProvider.GetUtcNow() + delay;
        if (nextAttemptAt >= delivery.ExpiresAt)
        {
            if (countAttempt)
            {
                return false;
            }

            // The circuit is open at the very end of the retry window: there is no time left for another attempt.
            logger.LogError("Delivery {DeliveryId} expired while the provider was unavailable.", delivery.DeliveryId);
            await SaveAsync(() => store.Complete(delivery.DeliveryId, DeliveryStatus.Expired, failure.Code, failure.Message, null)).ConfigureAwait(false);
            return true;
        }

        if (countAttempt)
        {
            logger.LogWarning(
                failure,
                "Attempt {Attempt} of delivery {DeliveryId} from {From} failed ({Code}). Next attempt in {Delay}.",
                delivery.Attempt,
                delivery.DeliveryId,
                delivery.FromEmail,
                failure.Code,
                delay);
        }

        await SaveAsync(() => store.Reschedule(delivery.DeliveryId, nextAttemptAt, failure.Code, failure.Message, countAttempt)).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Doubles from one second to fifteen minutes, varied by 20% so that waiting messages do not all return at once.
    /// </summary>
    internal static TimeSpan GetRetryDelay(int attempt)
    {
        var seconds = Math.Min(Math.Pow(2, Math.Min(attempt - 1, 20)), MaxRetryDelay.TotalSeconds);
#pragma warning disable CA5394 // Jitter does not need cryptographic randomness.
        return TimeSpan.FromSeconds(seconds * (0.8 + (Random.Shared.NextDouble() * 0.4)));
#pragma warning restore CA5394
    }

    /// <summary>
    /// Losing a result would later report a sent message as unknown, so short storage problems are waited out.
    /// </summary>
    private async Task SaveAsync(Action save)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                save();
                return;
            }
            catch (SqliteException ex) when (attempt < StorageAttempts)
            {
                logger.LogWarning(ex, "Saving a delivery result failed (attempt {Attempt} of {MaxAttempts}).", attempt, StorageAttempts);
                await Task.Delay(TimeSpan.FromSeconds(attempt)).ConfigureAwait(false);
            }
        }
    }

    // One breaker per sender, because senders can use different servers and accounts of the same provider.
    private ResiliencePipeline GetCircuitBreaker(string senderEmail) =>
        circuitBreakers.GetOrAdd(senderEmail, sender => new ResiliencePipelineBuilder { TimeProvider = timeProvider }
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions
            {
                FailureRatio = 0.5,
                MinimumThroughput = 5,
                SamplingDuration = TimeSpan.FromMinutes(1),
                BreakDuration = CircuitBreakDuration,
                ShouldHandle = new PredicateBuilder().Handle<DeliveryException>(ex =>
                    ex.Kind is DeliveryFailureKind.Transient or DeliveryFailureKind.OutcomeUnknown),
                OnOpened = args =>
                {
                    logger.LogError("Sending from {From} is paused for {Duration} after repeated provider failures.", sender, args.BreakDuration);
                    return default;
                },
                OnClosed = _ =>
                {
                    logger.LogInformation("Sending from {From} has resumed.", sender);
                    return default;
                }
            })
            .Build());
}

/// <summary>
/// Resolves claims of crashed processes and deletes old results.
/// </summary>
public sealed class OutboxMaintenance(OutboxStore store, ILogger<OutboxMaintenance> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                try
                {
                    foreach (var deliveryId in store.RecoverExpiredLeases())
                    {
                        logger.LogError("The outcome of delivery {DeliveryId} is unknown: the service stopped while transmitting it.", deliveryId);
                    }

                    var deleted = store.DeleteOldMessages();
                    if (deleted > 0)
                    {
                        logger.LogInformation("Deleted {Count} old message results.", deleted);
                    }
                }
                catch (SqliteException ex)
                {
                    logger.LogError(ex, "Outbox maintenance failed and will be repeated.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }
}
