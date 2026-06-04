namespace MailService.Api.Configuration;

/// <summary>
/// Optional remote telemetry destinations loaded from configuration.
/// </summary>
public sealed class TelemetryConfiguration
{
    /// <summary>
    /// Application Insights connection string used by Azure Monitor OpenTelemetry when Azure telemetry is configured.
    /// </summary>
    public string? ApplicationInsightsConnectionString { get; init; }

    /// <summary>
    /// Zipkin collector endpoint used only when Application Insights is not configured.
    /// </summary>
    public Uri? ZipkinEndpoint { get; init; }

    /// <summary>
    /// Indicates whether Azure Monitor should be configured as the remote telemetry destination.
    /// </summary>
    public bool HasApplicationInsights => !string.IsNullOrWhiteSpace(ApplicationInsightsConnectionString);

    /// <summary>
    /// Indicates whether Zipkin should be configured as the remote trace destination.
    /// </summary>
    public bool HasZipkin => ZipkinEndpoint is not null;
}
