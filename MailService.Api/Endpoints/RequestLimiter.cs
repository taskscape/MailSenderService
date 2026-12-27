using System.Threading.RateLimiting;
using MailService.Api.Configuration;
using Microsoft.Extensions.Options;

namespace MailService.Api.Endpoints;

/// <summary>
/// Limits how much mail the service accepts and how many failed logins one address can cause.
/// </summary>
public sealed class RequestLimiter : IDisposable
{
    private readonly FixedWindowRateLimiter recipients;
    private readonly PartitionedRateLimiter<string> failedLoginsByAddress;

    public RequestLimiter(IOptions<MailServiceOptions> options)
    {
        recipients = new FixedWindowRateLimiter(PerMinute(options.Value.MaxRecipientsPerMinute));
        failedLoginsByAddress = PartitionedRateLimiter.Create<string, string>(address =>
            RateLimitPartition.GetFixedWindowLimiter(address, _ => PerMinute(options.Value.MaxFailedLoginsPerAddressPerMinute)));
    }

    /// <returns>Null when allowed, otherwise the time to wait.</returns>
    public TimeSpan? TryAcquireRecipients(int recipientCount) => GetWaitingTime(recipients.AttemptAcquire(recipientCount));

    /// <returns>Null when allowed, otherwise the time to wait.</returns>
    public TimeSpan? TryAcquireFailedLogin(string remoteAddress) => GetWaitingTime(failedLoginsByAddress.AttemptAcquire(remoteAddress));

    public void Dispose()
    {
        recipients.Dispose();
        failedLoginsByAddress.Dispose();
    }

    private static TimeSpan? GetWaitingTime(RateLimitLease lease)
    {
        using (lease)
        {
            return lease.IsAcquired ? null
                : lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter) ? retryAfter
                : TimeSpan.FromMinutes(1);
        }
    }

    private static FixedWindowRateLimiterOptions PerMinute(int permitLimit) =>
        new() { PermitLimit = permitLimit, Window = TimeSpan.FromMinutes(1) };
}
