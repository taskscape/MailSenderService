using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Amazon;
using Azure.Communication.Email;
using MailService.Api.Configuration;

namespace MailService.Api.Infrastructure;

public static partial class EnvFileReader
{
    private const string ApplicationInsightsConnectionStringKey = "APPLICATIONINSIGHTS_CONNECTION_STRING";
    private const string MailSenderConfigJsonKey = "MAIL_SENDER_CONFIG_JSON";
    private const string OtlpEndpointKey = "OTEL_EXPORTER_OTLP_ENDPOINT";
    private const string OtlpProtocolKey = "OTEL_EXPORTER_OTLP_PROTOCOL";
    private const string OpenTelemetryZipkinEndpointKey = "OTEL_EXPORTER_ZIPKIN_ENDPOINT";
    private const string ZipkinEndpointKey = "ZIPKIN_ENDPOINT";

    private static readonly JsonSerializerOptions SenderConfigurationSerializerOptions = new()
    {
        // Reason: operators should not need to match C# property casing exactly when editing .env JSON by hand.
        PropertyNameCaseInsensitive = true,
        // A misspelt "username" would otherwise be ignored and the service would send without logging in.
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    /// <summary>
    /// Reads sender/provider secrets from a .env file in key=value format.
    /// </summary>
    /// <param name="path">Absolute path to .env file.</param>
    /// <returns>Parsed and validated secret configuration.</returns>
    /// <exception cref="InvalidOperationException">Thrown when required keys are missing or invalid.</exception>
    public static SecretConfiguration Load(string path)
    {
        var warnings = new List<string>();
        var entries = ParseEnv(path, warnings);

        var senderConfigJson = ReadOptionalValue(entries, MailSenderConfigJsonKey)
            ?? throw new InvalidOperationException(File.Exists(path)
                ? $"Missing required {MailSenderConfigJsonKey} value in '{path}' or the process environment."
                : $"Missing .env file at '{path}', and {MailSenderConfigJsonKey} is not set in the process environment.");

        var senderByEmail = DeserializeSenderConfigurations(senderConfigJson);
        if (senderByEmail.Count == 0)
        {
            throw new InvalidOperationException($"{MailSenderConfigJsonKey} must contain at least one sender mapping.");
        }

        foreach (var (senderEmail, configuration) in senderByEmail)
        {
            ValidateSenderConfiguration(senderEmail, configuration);
            if (configuration.Provider == EmailProviderKind.AzureEmailCommunicationService)
            {
                warnings.Add(
                    $"Sender '{senderEmail}' uses Azure Communication Services Email, which Microsoft retires on 30 September 2028. Plan a move to another provider.");
            }
        }

        var telemetry = ReadTelemetryConfiguration(entries);
        if (telemetry.ZipkinEndpoint is not null)
        {
            warnings.Add($"The Zipkin exporter is deprecated. Use {OtlpEndpointKey} instead; Zipkin itself accepts OTLP through an OpenTelemetry collector.");
        }

        return new SecretConfiguration
        {
            SenderByEmail = senderByEmail,
            Telemetry = telemetry,
            Warnings = warnings
        };
    }

    /// <summary>
    /// Parses key=value lines from an .env file while skipping comments.
    /// </summary>
    /// <param name="path">Absolute path to .env file; a missing file yields no entries.</param>
    /// <param name="warnings">Receives a message for every ignored or repeated line.</param>
    /// <returns>Case-insensitive dictionary containing .env keys.</returns>
    private static Dictionary<string, string> ParseEnv(string path, List<string> warnings)
    {
        var dictionary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path))
        {
            return dictionary;
        }

        var lineNumber = 0;
        foreach (var rawLine in File.ReadLines(path))
        {
            lineNumber++;
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var separatorIndex = line.IndexOf('=');
            if (separatorIndex < 1)
            {
                // Only the line number is reported, because the content may be part of a broken-up secret.
                warnings.Add($"Line {lineNumber} of '{path}' is ignored because it is not in KEY=value format.");
                continue;
            }

            var key = line[..separatorIndex].Trim();
            var value = line[(separatorIndex + 1)..].Trim();

            // Assumption: quoted values should be treated as raw string values without wrapping quotes.
            if (value.Length >= 2 && value.StartsWith('"') && value.EndsWith('"'))
            {
                value = value[1..^1];
            }

            if (dictionary.ContainsKey(key))
            {
                warnings.Add($"Line {lineNumber} of '{path}' sets {key} again; the last value is used.");
            }

            dictionary[key] = value;
        }

        return dictionary;
    }

    /// <summary>
    /// Reads optional remote telemetry configuration from .env or process environment variables.
    /// </summary>
    /// <param name="entries">Parsed .env entries.</param>
    /// <returns>Telemetry configuration; empty when no remote destination is configured.</returns>
    /// <exception cref="InvalidOperationException">Thrown when an optional telemetry value is malformed.</exception>
    private static TelemetryConfiguration ReadTelemetryConfiguration(IReadOnlyDictionary<string, string> entries)
    {
        var applicationInsightsConnectionString = ReadOptionalValue(entries, ApplicationInsightsConnectionStringKey);

        return new TelemetryConfiguration
        {
            ApplicationInsightsConnectionString = applicationInsightsConnectionString,
            OtlpEndpoint = ReadOptionalHttpUri(entries, OtlpEndpointKey),
            OtlpOverHttp = ReadOptionalValue(entries, OtlpProtocolKey) switch
            {
                null or "grpc" => false,
                "http/protobuf" => true,
                _ => throw new InvalidOperationException($"{OtlpProtocolKey} must be 'grpc' or 'http/protobuf'.")
            },
            ZipkinEndpoint = ReadOptionalHttpUri(entries, ZipkinEndpointKey, OpenTelemetryZipkinEndpointKey)
        };
    }

    private static Uri? ReadOptionalHttpUri(IReadOnlyDictionary<string, string> entries, params string[] keys)
    {
        var value = ReadOptionalValue(entries, keys);
        if (value is null)
        {
            return null;
        }

        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri
            : throw new InvalidOperationException($"{string.Join(" or ", keys)} must be an absolute http or https URI.");
    }

    /// <summary>
    /// Reads the first configured value from .env first and environment variables second.
    /// </summary>
    /// <param name="entries">Parsed .env entries.</param>
    /// <param name="keys">Configuration keys to inspect in priority order.</param>
    /// <returns>The first non-empty value, or null when none is present.</returns>
    private static string? ReadOptionalValue(IReadOnlyDictionary<string, string> entries, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (entries.TryGetValue(key, out var envFileValue) && !string.IsNullOrWhiteSpace(envFileValue))
            {
                // Reason: .env values are explicit app-local configuration and should override process-level defaults.
                return envFileValue.Trim();
            }

            var environmentValue = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrWhiteSpace(environmentValue))
            {
                return environmentValue.Trim();
            }
        }

        return null;
    }

    /// <summary>
    /// Parses the sender/provider JSON while preserving duplicate-key detection before deserialization can overwrite values.
    /// </summary>
    /// <param name="senderConfigJson">JSON object keyed by sender e-mail address.</param>
    /// <returns>Case-insensitive sender mapping for request-time lookup.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the sender JSON is malformed or contains duplicate senders.</exception>
    private static Dictionary<string, SenderEmailConfiguration> DeserializeSenderConfigurations(string senderConfigJson)
    {
        using var document = ParseSenderJson(senderConfigJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException($"{MailSenderConfigJsonKey} must be a JSON object keyed by sender e-mail.");
        }

        var senderByEmail = new Dictionary<string, SenderEmailConfiguration>(StringComparer.OrdinalIgnoreCase);
        foreach (var senderProperty in document.RootElement.EnumerateObject())
        {
            var senderEmail = senderProperty.Name.Trim();
            if (senderEmail.Length == 0)
            {
                throw new InvalidOperationException($"{MailSenderConfigJsonKey} contains an empty sender e-mail key.");
            }

            // Reason: duplicate sender keys would make provider selection ambiguous, so duplicates are rejected before request handling.
            if (senderByEmail.ContainsKey(senderEmail))
            {
                throw new InvalidOperationException($"{MailSenderConfigJsonKey} contains duplicate configuration for sender '{senderEmail}'.");
            }

            senderByEmail.Add(senderEmail, DeserializeSender(senderEmail, senderProperty.Value));
        }

        return senderByEmail;
    }

    private static JsonDocument ParseSenderJson(string senderConfigJson)
    {
        try
        {
            return JsonDocument.Parse(senderConfigJson);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"{MailSenderConfigJsonKey} is not valid JSON near character {ex.BytePositionInLine + 1}. The whole value must be on one line.",
                ex);
        }
    }

    private static SenderEmailConfiguration DeserializeSender(string senderEmail, JsonElement value)
    {
        try
        {
            return value.Deserialize<SenderEmailConfiguration>(SenderConfigurationSerializerOptions)
                ?? throw new InvalidOperationException($"{MailSenderConfigJsonKey} contains an empty configuration for sender '{senderEmail}'.");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"{MailSenderConfigJsonKey} has an unknown or invalid setting for sender '{senderEmail}' at '{ex.Path}'. " +
                $"Supported providers: {string.Join(", ", Enum.GetNames<EmailProviderKind>())}.",
                ex);
        }
    }

    /// <summary>
    /// Validates a sender mapping and enforces one configured provider for that sender.
    /// </summary>
    /// <param name="keyEmail">Dictionary key that represents sender e-mail.</param>
    /// <param name="configuration">Sender/provider configuration to validate.</param>
    /// <exception cref="InvalidOperationException">Thrown when a required field is missing.</exception>
    private static void ValidateSenderConfiguration(string keyEmail, SenderEmailConfiguration configuration)
    {
        if (!EmailAddressValidator.IsValid(keyEmail))
        {
            throw new InvalidOperationException($"Sender mapping key '{keyEmail}' must be a valid e-mail address.");
        }

        if (configuration.Provider is null)
        {
            throw new InvalidOperationException($"Provider is required for sender '{keyEmail}'.");
        }

        var configuredProviderCount =
            (configuration.Smtp is null ? 0 : 1) +
            (configuration.AmazonSes is null ? 0 : 1) +
            (configuration.AzureEmailCommunicationService is null ? 0 : 1);

        // Reason: every sender address must route to one provider only, otherwise the delivery path is ambiguous.
        if (configuredProviderCount != 1)
        {
            throw new InvalidOperationException($"Sender '{keyEmail}' must configure exactly one provider block.");
        }

        switch (configuration.Provider)
        {
            case EmailProviderKind.Smtp:
                ValidateSmtpConfiguration(keyEmail, configuration.Smtp);
                break;
            case EmailProviderKind.AmazonSes:
                ValidateAmazonSesConfiguration(keyEmail, configuration.AmazonSes);
                break;
            default:
                ValidateAzureEmailCommunicationServiceConfiguration(keyEmail, configuration.AzureEmailCommunicationService);
                break;
        }
    }

    /// <summary>
    /// Validates SMTP provider settings for a sender mapping.
    /// </summary>
    /// <param name="keyEmail">Dictionary key that represents sender e-mail.</param>
    /// <param name="configuration">SMTP provider configuration to validate.</param>
    /// <exception cref="InvalidOperationException">Thrown when SMTP settings are missing or invalid.</exception>
    private static void ValidateSmtpConfiguration(string keyEmail, SmtpServerConfiguration? configuration)
    {
        if (configuration is null)
        {
            throw new InvalidOperationException($"Sender '{keyEmail}' uses provider {EmailProviderKind.Smtp} but has no smtp configuration.");
        }

        if (string.IsNullOrWhiteSpace(configuration.Host))
        {
            throw new InvalidOperationException($"SMTP host is required for sender '{keyEmail}'.");
        }

        if (configuration.Port is < 1 or > 65535)
        {
            throw new InvalidOperationException($"SMTP port must be between 1 and 65535 for sender '{keyEmail}'.");
        }

        if (Uri.CheckHostName(configuration.Host) == UriHostNameType.Unknown)
        {
            throw new InvalidOperationException($"SMTP host '{configuration.Host}' is invalid for sender '{keyEmail}'.");
        }

        var hasUsername = !string.IsNullOrWhiteSpace(configuration.Username);
        var hasPassword = !string.IsNullOrWhiteSpace(configuration.Password);
        if (hasUsername != hasPassword)
        {
            throw new InvalidOperationException($"SMTP username and password must be provided together for sender '{keyEmail}'.");
        }
    }

    /// <summary>
    /// Validates Amazon SES provider settings for a sender mapping.
    /// </summary>
    /// <param name="keyEmail">Dictionary key that represents sender e-mail.</param>
    /// <param name="configuration">Amazon SES provider configuration to validate.</param>
    /// <exception cref="InvalidOperationException">Thrown when SES settings are missing or invalid.</exception>
    private static void ValidateAmazonSesConfiguration(string keyEmail, AmazonSesConfiguration? configuration)
    {
        if (configuration is null)
        {
            throw new InvalidOperationException($"Sender '{keyEmail}' uses provider {EmailProviderKind.AmazonSes} but has no amazonSes configuration.");
        }

        if (string.IsNullOrWhiteSpace(configuration.Region))
        {
            throw new InvalidOperationException($"Amazon SES region is required for sender '{keyEmail}'.");
        }

        // The naming pattern keeps regions working that are newer than the installed AWS SDK.
        if (RegionEndpoint.EnumerableAllRegions.All(region => region.SystemName != configuration.Region) &&
            !AwsRegionPattern().IsMatch(configuration.Region))
        {
            throw new InvalidOperationException($"Amazon SES region '{configuration.Region}' is not an AWS region name for sender '{keyEmail}'.");
        }

        var hasAccessKey = !string.IsNullOrWhiteSpace(configuration.AccessKeyId);
        var hasSecretKey = !string.IsNullOrWhiteSpace(configuration.SecretAccessKey);
        if (hasAccessKey != hasSecretKey)
        {
            throw new InvalidOperationException($"Amazon SES accessKeyId and secretAccessKey must be provided together for sender '{keyEmail}'.");
        }

        if (!string.IsNullOrWhiteSpace(configuration.SessionToken) && (!hasAccessKey || !hasSecretKey))
        {
            throw new InvalidOperationException($"Amazon SES sessionToken requires accessKeyId and secretAccessKey for sender '{keyEmail}'.");
        }
    }

    /// <summary>
    /// Validates Azure Email Communication Service provider settings for a sender mapping.
    /// </summary>
    /// <param name="keyEmail">Dictionary key that represents sender e-mail.</param>
    /// <param name="configuration">Azure provider configuration to validate.</param>
    /// <exception cref="InvalidOperationException">Thrown when Azure settings are missing or invalid.</exception>
    private static void ValidateAzureEmailCommunicationServiceConfiguration(
        string keyEmail,
        AzureEmailCommunicationServiceConfiguration? configuration)
    {
        if (configuration is null)
        {
            throw new InvalidOperationException(
                $"Sender '{keyEmail}' uses provider {EmailProviderKind.AzureEmailCommunicationService} but has no azureEmailCommunicationService configuration.");
        }

        if (string.IsNullOrWhiteSpace(configuration.ConnectionString))
        {
            throw new InvalidOperationException($"Azure Email Communication Service connectionString is required for sender '{keyEmail}'.");
        }

        try
        {
            // Reason: constructing the SDK client validates connection-string shape at startup without contacting Azure.
            _ = new EmailClient(configuration.ConnectionString);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            throw new InvalidOperationException(
                $"Azure Email Communication Service connectionString is invalid for sender '{keyEmail}'.",
                ex);
        }
    }

    [GeneratedRegex("^[a-z]{2}(-[a-z]+)+-[0-9]$")]
    private static partial Regex AwsRegionPattern();
}
