using System.Text.Json;
using MailService.Api.Configuration;

namespace MailService.Api.Infrastructure;

public static class EnvFileReader
{
    /// <summary>
    /// Reads service secrets from a .env file in key=value format.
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

        if (!entries.TryGetValue("MAIL_API_KEY", out var apiKey) || string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Missing required MAIL_API_KEY value in .env.");
        }

        if (!entries.TryGetValue("SMTP_CONFIG_JSON", out var smtpConfigJson) || string.IsNullOrWhiteSpace(smtpConfigJson))
        {
            throw new InvalidOperationException("Missing required SMTP_CONFIG_JSON value in .env.");
        }

        var smtpByFromEmail = JsonSerializer.Deserialize<Dictionary<string, SmtpServerConfiguration>>(
            smtpConfigJson,
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

        if (smtpByFromEmail is null || smtpByFromEmail.Count == 0)
        {
            throw new InvalidOperationException("SMTP_CONFIG_JSON must contain at least one SMTP mapping.");
        }

        foreach (var pair in smtpByFromEmail)
        {
            ValidateSmtpConfiguration(pair.Key, pair.Value);
        }

        return new SecretConfiguration
        {
            ApiKey = apiKey,
            SmtpByFromEmail = smtpByFromEmail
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
    /// Validates a single SMTP mapping and enforces minimal required fields.
    /// </summary>
    /// <param name="keyEmail">Dictionary key that represents sender e-mail.</param>
    /// <param name="configuration">SMTP configuration to validate.</param>
    /// <exception cref="InvalidOperationException">Thrown when a required field is missing.</exception>
    private static void ValidateSmtpConfiguration(string keyEmail, SmtpServerConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(keyEmail))
        {
            throw new InvalidOperationException("SMTP mapping key must be a non-empty e-mail address.");
        }

        if (string.IsNullOrWhiteSpace(configuration.Host))
        {
            throw new InvalidOperationException($"SMTP host is required for mapping '{keyEmail}'.");
        }

        if (configuration.Port <= 0)
        {
            throw new InvalidOperationException($"SMTP port must be greater than zero for mapping '{keyEmail}'.");
        }

        if (string.IsNullOrWhiteSpace(configuration.FromEmail))
        {
            throw new InvalidOperationException($"FromEmail is required for mapping '{keyEmail}'.");
        }
    }
}
