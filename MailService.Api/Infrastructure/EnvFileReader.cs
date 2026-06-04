using System.Net.Mail;
using System.Text.Json;
using Azure.Communication.Email;
using MailService.Api.Configuration;

namespace MailService.Api.Infrastructure;

public static class EnvFileReader
{
    private const string ApplicationInsightsConnectionStringKey = "APPLICATIONINSIGHTS_CONNECTION_STRING";
    private const string MailSenderConfigJsonKey = "MAIL_SENDER_CONFIG_JSON";
    private const string OpenTelemetryZipkinEndpointKey = "OTEL_EXPORTER_ZIPKIN_ENDPOINT";
    private const string ZipkinEndpointKey = "ZIPKIN_ENDPOINT";

    private static readonly JsonSerializerOptions SenderConfigurationSerializerOptions = new()
    {
        // Reason: operators should not need to match C# property casing exactly when editing .env JSON by hand.
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Reads sender/provider secrets from a .env file in key=value format.
    /// </summary>
    /// <param name="path">Absolute path to .env file.</param>
    /// <returns>Parsed and validated secret configuration.</returns>
    /// <exception cref="InvalidOperationException">Thrown when required keys are missing or invalid.</exception>
    public static SecretConfiguration Load(string path)
    {
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"Missing .env file at '{path}'.");
        }

        var entries = ParseEnv(path);

        if (!entries.TryGetValue(MailSenderConfigJsonKey, out var senderConfigJson) || string.IsNullOrWhiteSpace(senderConfigJson))
        {
            throw new InvalidOperationException($"Missing required {MailSenderConfigJsonKey} value in .env.");
        }

        var senderByEmail = DeserializeSenderConfigurations(senderConfigJson);
        if (senderByEmail.Count == 0)
        {
            throw new InvalidOperationException($"{MailSenderConfigJsonKey} must contain at least one sender mapping.");
        }

        foreach (var pair in senderByEmail)
        {
            ValidateSenderConfiguration(pair.Key, pair.Value);
        }

        return new SecretConfiguration
        {
            SenderByEmail = senderByEmail,
            Telemetry = ReadTelemetryConfiguration(entries)
        };
    }

    /// <summary>
    /// Parses key=value lines from an .env file while skipping comments.
    /// </summary>
    /// <param name="path">Absolute path to .env file.</param>
    /// <returns>Case-insensitive dictionary containing .env keys.</returns>
    private static Dictionary<string, string> ParseEnv(string path)
    {
        var dictionary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in File.ReadLines(path))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var separatorIndex = line.IndexOf('=');
            if (separatorIndex < 1)
            {
                continue;
            }

            var key = line[..separatorIndex].Trim();
            var value = line[(separatorIndex + 1)..].Trim();

            // Assumption: quoted values should be treated as raw string values without wrapping quotes.
            if (value.Length >= 2 && value.StartsWith('"') && value.EndsWith('"'))
            {
                value = value[1..^1];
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
        var zipkinEndpointValue = ReadOptionalValue(entries, ZipkinEndpointKey, OpenTelemetryZipkinEndpointKey);

        Uri? zipkinEndpoint = null;
        if (!string.IsNullOrWhiteSpace(zipkinEndpointValue) &&
            !Uri.TryCreate(zipkinEndpointValue, UriKind.Absolute, out zipkinEndpoint))
        {
            throw new InvalidOperationException(
                $"{ZipkinEndpointKey} or {OpenTelemetryZipkinEndpointKey} must be an absolute URI when configured.");
        }

        return new TelemetryConfiguration
        {
            ApplicationInsightsConnectionString = applicationInsightsConnectionString,
            ZipkinEndpoint = zipkinEndpoint
        };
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
        using var document = JsonDocument.Parse(senderConfigJson);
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

            var senderConfiguration = senderProperty.Value.Deserialize<SenderEmailConfiguration>(SenderConfigurationSerializerOptions);
            if (senderConfiguration is null)
            {
                throw new InvalidOperationException($"{MailSenderConfigJsonKey} contains an invalid configuration for sender '{senderEmail}'.");
            }

            senderByEmail.Add(senderEmail, senderConfiguration);
        }

        return senderByEmail;
    }

    /// <summary>
    /// Validates a sender mapping and enforces one configured provider for that sender.
    /// </summary>
    /// <param name="keyEmail">Dictionary key that represents sender e-mail.</param>
    /// <param name="configuration">Sender/provider configuration to validate.</param>
    /// <exception cref="InvalidOperationException">Thrown when a required field is missing.</exception>
    private static void ValidateSenderConfiguration(string keyEmail, SenderEmailConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(keyEmail))
        {
            throw new InvalidOperationException("Sender mapping key must be a non-empty e-mail address.");
        }

        if (!IsValidEmailAddress(keyEmail))
        {
            throw new InvalidOperationException($"Sender mapping key '{keyEmail}' must be a valid e-mail address.");
        }

        if (string.IsNullOrWhiteSpace(configuration.Provider))
        {
            throw new InvalidOperationException($"Provider is required for sender '{keyEmail}'.");
        }

        if (!EmailProviderNames.IsKnown(configuration.Provider))
        {
            throw new InvalidOperationException(
                $"Provider '{configuration.Provider}' is not supported for sender '{keyEmail}'. " +
                $"Supported providers: {EmailProviderNames.Smtp}, {EmailProviderNames.AmazonSes}, {EmailProviderNames.AzureEmailCommunicationService}.");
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

        if (string.Equals(configuration.Provider, EmailProviderNames.Smtp, StringComparison.OrdinalIgnoreCase))
        {
            ValidateSmtpConfiguration(keyEmail, configuration.Smtp);
            return;
        }

        if (string.Equals(configuration.Provider, EmailProviderNames.AmazonSes, StringComparison.OrdinalIgnoreCase))
        {
            ValidateAmazonSesConfiguration(keyEmail, configuration.AmazonSes);
            return;
        }

        ValidateAzureEmailCommunicationServiceConfiguration(keyEmail, configuration.AzureEmailCommunicationService);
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
            throw new InvalidOperationException($"Sender '{keyEmail}' uses provider {EmailProviderNames.Smtp} but has no smtp configuration.");
        }

        if (string.IsNullOrWhiteSpace(configuration.Host))
        {
            throw new InvalidOperationException($"SMTP host is required for sender '{keyEmail}'.");
        }

        if (configuration.Port <= 0)
        {
            throw new InvalidOperationException($"SMTP port must be greater than zero for sender '{keyEmail}'.");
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
            throw new InvalidOperationException($"Sender '{keyEmail}' uses provider {EmailProviderNames.AmazonSes} but has no amazonSes configuration.");
        }

        if (string.IsNullOrWhiteSpace(configuration.Region))
        {
            throw new InvalidOperationException($"Amazon SES region is required for sender '{keyEmail}'.");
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
                $"Sender '{keyEmail}' uses provider {EmailProviderNames.AzureEmailCommunicationService} but has no azureEmailCommunicationService configuration.");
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

    /// <summary>
    /// Performs basic e-mail address validation for sender configuration keys.
    /// </summary>
    /// <param name="emailAddress">E-mail address to validate.</param>
    /// <returns>True when the address can be parsed without rewriting it.</returns>
    private static bool IsValidEmailAddress(string emailAddress)
    {
        try
        {
            var parsedAddress = new MailAddress(emailAddress);
            return string.Equals(parsedAddress.Address, emailAddress, StringComparison.OrdinalIgnoreCase);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
