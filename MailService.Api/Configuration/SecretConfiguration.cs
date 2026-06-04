namespace MailService.Api.Configuration;

public sealed class SecretConfiguration
{
    /// <summary>
    /// Sender e-mail to provider mapping; the dictionary uses case-insensitive keys so request casing cannot change routing.
    /// </summary>
    public IReadOnlyDictionary<string, SenderEmailConfiguration> SenderByEmail { get; init; } =
        new Dictionary<string, SenderEmailConfiguration>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional remote telemetry destinations; local Serilog file logging is configured separately and always enabled.
    /// </summary>
    public TelemetryConfiguration Telemetry { get; init; } = new();
}
