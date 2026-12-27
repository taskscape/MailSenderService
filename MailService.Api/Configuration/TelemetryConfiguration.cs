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
    /// OpenTelemetry Protocol (OTLP) collector endpoint used when Application Insights is not configured.
    /// </summary>
    public Uri? OtlpEndpoint { get; init; }

    /// <summary>
    /// Uses OTLP over HTTP/protobuf (usually port 4318) instead of gRPC (usually port 4317).
    /// </summary>
    public bool OtlpOverHttp { get; init; }

    /// <summary>
    /// Zipkin collector endpoint used only when neither Application Insights nor OTLP is configured.
    /// </summary>
    public Uri? ZipkinEndpoint { get; init; }

    /// <summary>
    /// Indicates whether Azure Monitor should be configured as the remote telemetry destination.
    /// </summary>
    public bool HasApplicationInsights => !string.IsNullOrWhiteSpace(ApplicationInsightsConnectionString);

    /// <summary>
    /// Describes the remote destination that will be used, including configured destinations that are ignored.
    /// </summary>
    public string Describe()
    {
        var configured = new List<string>();
        if (HasApplicationInsights)
        {
            configured.Add("Application Insights");
        }

        if (OtlpEndpoint is not null)
        {
            configured.Add("OTLP");
        }

        if (ZipkinEndpoint is not null)
        {
            configured.Add("Zipkin");
        }

        return configured.Count switch
        {
            0 => "None",
            1 => configured[0],
            _ => $"{configured[0]} ({string.Join(", ", configured.Skip(1))} configured but ignored)"
        };
    }
}
