using System.Globalization;
using Serilog;
using Serilog.Core;
using Serilog.Debugging;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace MailService.Api.Infrastructure;

public static class LocalFileLogging
{
    private const long MaxFileSizeBytes = 100 * 1024 * 1024;
    private const int MaxFileCount = 50;
    private const string OutputTemplate =
        "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [trace:{TraceId}] [message:{MessageId}] {Message:lj}{NewLine}{Exception}";

    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    /// <summary>
    /// Creates the application logger. Files are always written; other destinations are added through <paramref name="providers"/>.
    /// </summary>
    /// <param name="environment">Host environment that supplies the application and environment names.</param>
    /// <param name="configuration">Application configuration; its optional "Serilog" section overrides the default levels.</param>
    /// <param name="logDirectory">Folder for the rolling log files.</param>
    /// <param name="providers">Receives events for remote exporters such as Application Insights.</param>
    public static Logger CreateLogger(
        IHostEnvironment environment,
        IConfiguration configuration,
        string logDirectory,
        LoggerProviderCollection providers)
    {
        // Without this, a full disk or a missing permission stops file logging silently.
        SelfLog.Enable(message => Console.Error.WriteLine($"Logging failure: {message}"));

        return new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
            .MinimumLevel.Override("Azure", LogEventLevel.Warning)
            .ReadFrom.Configuration(configuration)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("Application", environment.ApplicationName)
            .Enrich.WithProperty("Environment", environment.EnvironmentName)
            .WriteTo.Console(formatProvider: CultureInfo.InvariantCulture)
            .WriteTo.Providers(providers)
            .WriteTo.File(
                Path.Combine(logDirectory, "mailservice-.log"),
                outputTemplate: OutputTemplate,
                formatProvider: CultureInfo.InvariantCulture,
                rollingInterval: RollingInterval.Day,
                rollOnFileSizeLimit: true,
                fileSizeLimitBytes: MaxFileSizeBytes,
                retainedFileCountLimit: MaxFileCount,
                retainedFileTimeLimit: Retention,
                shared: true,
                flushToDiskInterval: TimeSpan.FromSeconds(1))
            .CreateLogger();
    }
}
