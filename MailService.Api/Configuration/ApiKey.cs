using System.Security.Cryptography;
using System.Text;

namespace MailService.Api.Configuration;

/// <summary>
/// The one key that callers must send. It comes from an environment variable and is kept in memory only as a hash.
/// </summary>
public sealed class ApiKey
{
    public const string VariableName = "MAIL_SENDER_API_KEY";
    private const int MinimumLength = 10;
    private const int RecommendedLength = 32;

    private readonly byte[] hash;

    private ApiKey(string value)
    {
        hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        IsShort = value.Length < RecommendedLength;
    }

    /// <summary>
    /// The key works, but a longer one would be better protected against guessing.
    /// </summary>
    public bool IsShort { get; }

    /// <exception cref="InvalidOperationException">Thrown when the variable is missing or unusable.</exception>
    public static ApiKey FromEnvironment() => Parse(Environment.GetEnvironmentVariable(VariableName));

    /// <exception cref="InvalidOperationException">Thrown when the value is missing or unusable.</exception>
    public static ApiKey Parse(string? value)
    {
        var key = value?.Trim();
        if (string.IsNullOrEmpty(key))
        {
            throw new InvalidOperationException(
                $"The environment variable {VariableName} is not set. In IIS, add it to the environment variables of the application pool.");
        }

        // The value itself is never part of the message, because startup errors are logged.
        return key.Length < MinimumLength || key.Any(character => !char.IsAscii(character) || char.IsWhiteSpace(character) || char.IsControl(character))
            ? throw new InvalidOperationException(
                $"The environment variable {VariableName} must have at least {MinimumLength} characters, without spaces or non-ASCII characters.")
            : new ApiKey(key);
    }

    /// <summary>
    /// Compares in constant time, so response times reveal nothing about the key.
    /// </summary>
    public bool Matches(string? candidate) =>
        !string.IsNullOrWhiteSpace(candidate) &&
        CryptographicOperations.FixedTimeEquals(hash, SHA256.HashData(Encoding.UTF8.GetBytes(candidate.Trim())));
}
