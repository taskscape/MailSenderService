using System.Security.Cryptography;
using System.Text.Json;
using MailService.Api.Configuration;

namespace MailService.Api.Infrastructure;

public static class ApiKeyConfigurationFile
{
    private const int GeneratedKeyCount = 10;
    private const int GeneratedKeyLength = 10;
    private const string KeyAlphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        // Reason: the API key file is a human-maintained configuration file after first generation, so indentation improves safe edits.
        WriteIndented = true,
        // Reason: generated JSON should match the repository's camelCase configuration examples while accepting existing casing variations.
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Loads API keys from disk, generating the initial machine-local file when it does not yet exist.
    /// </summary>
    /// <param name="path">Absolute path to the API keys configuration file.</param>
    /// <returns>Validated API key configuration.</returns>
    /// <exception cref="InvalidOperationException">Thrown when an existing API key file is invalid.</exception>
    public static ApiKeyConfiguration LoadOrCreate(string path)
    {
        if (!File.Exists(path))
        {
            // Reason: the first startup on a machine creates the baseline ten keys once, then later startups preserve the same file.
            CreateInitialApiKeysFile(path);
        }

        var file = JsonSerializer.Deserialize<ApiKeysFile>(File.ReadAllText(path), SerializerOptions);
        if (file is null)
        {
            throw new InvalidOperationException($"API keys file '{path}' is invalid JSON.");
        }

        var validApiKeys = ValidateApiKeys(path, file.ApiKeys);
        return new ApiKeyConfiguration
        {
            ValidApiKeys = validApiKeys
        };
    }

    /// <summary>
    /// Creates the initial API key file with ten independently generated random keys.
    /// </summary>
    /// <param name="path">Absolute path where the API key file should be created.</param>
    private static void CreateInitialApiKeysFile(string path)
    {
        var directoryPath = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directoryPath))
        {
            Directory.CreateDirectory(directoryPath);
        }

        var generatedKeys = new HashSet<string>(StringComparer.Ordinal);
        while (generatedKeys.Count < GeneratedKeyCount)
        {
            // Reason: each key is generated independently; the set only guards against an unlikely duplicate before writing the file.
            generatedKeys.Add(GenerateApiKey());
        }

        var file = new ApiKeysFile
        {
            ApiKeys = [.. generatedKeys]
        };

        File.WriteAllText(path, JsonSerializer.Serialize(file, SerializerOptions));
    }

    /// <summary>
    /// Generates one random alphanumeric API key.
    /// </summary>
    /// <returns>A 10-character API key.</returns>
    private static string GenerateApiKey()
    {
        return string.Create(GeneratedKeyLength, KeyAlphabet, static (characters, alphabet) =>
        {
            for (var index = 0; index < characters.Length; index++)
            {
                // Reason: RandomNumberGenerator provides cryptographic randomness for credentials instead of predictable pseudo-random output.
                characters[index] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
            }
        });
    }

    /// <summary>
    /// Validates keys read from the API key file and preserves support for more than the initially generated ten keys.
    /// </summary>
    /// <param name="path">Absolute path to the API keys configuration file for error reporting.</param>
    /// <param name="apiKeys">Keys read from the file.</param>
    /// <returns>Validated distinct API keys.</returns>
    private static HashSet<string> ValidateApiKeys(string path, IReadOnlyList<string>? apiKeys)
    {
        if (apiKeys is null || apiKeys.Count == 0)
        {
            throw new InvalidOperationException($"API keys file '{path}' must contain at least one API key.");
        }

        var validApiKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawApiKey in apiKeys)
        {
            var apiKey = rawApiKey.Trim();
            if (apiKey.Length != GeneratedKeyLength || apiKey.Any(character => !char.IsAsciiLetterOrDigit(character)))
            {
                throw new InvalidOperationException($"API keys file '{path}' contains a key that is not a 10-character alphanumeric value.");
            }

            // Reason: duplicate keys do not add another valid credential and usually indicate a manual configuration mistake.
            if (!validApiKeys.Add(apiKey))
            {
                throw new InvalidOperationException($"API keys file '{path}' contains duplicate API key values.");
            }
        }

        return validApiKeys;
    }

    private sealed class ApiKeysFile
    {
        /// <summary>
        /// API keys accepted by the send endpoint; administrators may add more than ten values to this array.
        /// </summary>
        public List<string> ApiKeys { get; init; } = [];
    }
}
