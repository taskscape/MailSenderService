using System.Globalization;
using MailService.Api.Outbox;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace MailService.Api.Infrastructure;

/// <summary>
/// Reports whether messages can be stored and whether they are being delivered in reasonable time.
/// </summary>
public sealed class OutboxHealthCheck(OutboxStore store, TimeProvider timeProvider) : IHealthCheck
{
    private static readonly TimeSpan MaxExpectedAge = TimeSpan.FromMinutes(15);

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var backlog = store.GetBacklog();
            var age = timeProvider.GetUtcNow() - (backlog.OldestCreatedAt ?? timeProvider.GetUtcNow());
            // Degraded still answers 200: taking the service out of rotation would not help an unavailable provider.
            return Task.FromResult(age > MaxExpectedAge
                ? HealthCheckResult.Degraded(string.Create(
                    CultureInfo.InvariantCulture, $"{backlog.Pending} deliveries are waiting, the oldest for {age.TotalMinutes:F0} minutes."))
                : HealthCheckResult.Healthy());
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy("The outbox cannot be read.", ex));
        }
    }
}
