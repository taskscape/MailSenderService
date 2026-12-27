using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace MailService.Api.Outbox;

/// <summary>
/// Metrics and traces for mail delivery, exported to the configured telemetry destination.
/// </summary>
public sealed class MailTelemetry
{
    public const string Name = "MailService.Api";

    public static readonly ActivitySource ActivitySource = new(Name);

    private readonly Histogram<double> attemptDuration;
    private readonly Counter<long> rejectedRequests;

    public MailTelemetry(IMeterFactory meterFactory, OutboxStore store, ILogger<MailTelemetry> logger)
    {
        var meter = meterFactory.Create(Name);
        attemptDuration = meter.CreateHistogram<double>(
            "mail.delivery.attempt.duration", "s", "Duration of delivery attempts by provider and outcome.");
        rejectedRequests = meter.CreateCounter<long>(
            "mail.requests.rejected", "{request}", "Requests rejected before a message was stored.");
        meter.CreateObservableGauge(
            "mail.outbox.pending",
            () =>
            {
                try
                {
                    return store.GetBacklog().Pending;
                }
                catch (Microsoft.Data.Sqlite.SqliteException ex)
                {
                    logger.LogWarning(ex, "The outbox size could not be measured.");
                    return -1;
                }
            },
            "{delivery}",
            "Deliveries waiting to be sent; -1 when the outbox cannot be read.");
    }

    public void RecordAttempt(string provider, string outcome, TimeSpan duration) =>
        attemptDuration.Record(
            duration.TotalSeconds,
            new KeyValuePair<string, object?>("provider", provider),
            new KeyValuePair<string, object?>("outcome", outcome));

    public void RecordRejectedRequest(string code) =>
        rejectedRequests.Add(1, new KeyValuePair<string, object?>("code", code));
}
