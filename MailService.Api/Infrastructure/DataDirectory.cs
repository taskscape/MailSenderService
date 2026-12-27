namespace MailService.Api.Infrastructure;

/// <summary>
/// Locations of everything the service reads or writes at runtime.
/// </summary>
public sealed class DataDirectory
{
    private DataDirectory(string root) => Root = root;

    public string Root { get; }

    public string EnvFile => Path.Combine(Root, ".env");

    public string OutboxDatabase => Path.Combine(Root, "outbox.db");

    public string Logs => Path.Combine(Root, "logs");

    /// <summary>
    /// Resolves the configured folder; relative paths and an empty value are based on the application folder.
    /// </summary>
    public static DataDirectory Resolve(string? configuredPath, string contentRootPath) =>
        new(string.IsNullOrWhiteSpace(configuredPath)
            ? contentRootPath
            : Path.GetFullPath(Environment.ExpandEnvironmentVariables(configuredPath.Trim()), contentRootPath));

    /// <summary>
    /// Verifies write access up front, because a missing permission otherwise surfaces later as an unrelated error.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when the folder cannot be written.</exception>
    public void EnsureWritable()
    {
        var probe = Path.Combine(Root, $".write-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(Logs);
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"The data directory '{Root}' is not writable by '{Environment.UserName}'. " +
                "Grant this account Modify permission, or set MailService:DataDirectory to a writable folder.",
                ex);
        }
    }
}
