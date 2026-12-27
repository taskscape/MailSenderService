using MailService.Api.Configuration;

namespace MailService.Api.Infrastructure;

/// <summary>
/// Holds the current senders and replaces them when the .env file changes.
/// </summary>
public sealed class ConfigurationStore(DataDirectory dataDirectory, SecretConfiguration secrets)
{
    private volatile SecretConfiguration secrets = secrets;
    private FileVersion version = FileVersion.Of(dataDirectory.EnvFile);

    public SecretConfiguration Secrets => secrets;

    /// <summary>
    /// Loads a changed file. An invalid file is reported once and the previous configuration stays active.
    /// </summary>
    public void ReloadChangedFile(ILogger logger)
    {
        var path = dataDirectory.EnvFile;
        var current = FileVersion.Of(path);
        if (current == version)
        {
            return;
        }

        version = current;
        try
        {
            var loaded = EnvFileReader.Load(path);
            foreach (var warning in loaded.Warnings)
            {
                logger.LogWarning("Configuration: {Warning}", warning);
            }

            secrets = loaded;
            logger.LogInformation("Reloaded {Path}.", path);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Changed file {Path} was not applied; the previous configuration stays active.", path);
        }
    }

    private readonly record struct FileVersion(DateTime LastWriteUtc, long Length)
    {
        public static FileVersion Of(string path)
        {
            var file = new FileInfo(path);
            return file.Exists ? new FileVersion(file.LastWriteTimeUtc, file.Length) : default;
        }
    }
}

/// <summary>
/// Polls for changes of the .env file. Polling is used because file system events are unreliable on network and virtual drives.
/// </summary>
public sealed class ConfigurationReloadService(ConfigurationStore store, ILogger<ConfigurationReloadService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                store.ReloadChangedFile(logger);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }
}
