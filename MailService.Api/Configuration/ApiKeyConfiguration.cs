namespace MailService.Api.Configuration;

/// <summary>
/// API keys allowed to submit mail sending requests.
/// </summary>
public sealed class ApiKeyConfiguration
{
    /// <summary>
    /// Valid API keys loaded from the machine-local API keys file.
    /// </summary>
    public IReadOnlySet<string> ValidApiKeys { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Checks a caller-supplied key against the loaded key set.
    /// </summary>
    /// <param name="apiKey">API key supplied in the request body.</param>
    /// <returns>True when the supplied key matches one configured key.</returns>
    public bool Contains(string? apiKey)
    {
        // Reason: blank keys must be denied before lookup so missing credentials and invalid credentials follow the same 401 path.
        return !string.IsNullOrWhiteSpace(apiKey) && ValidApiKeys.Contains(apiKey.Trim());
    }
}
