using Serilog;
using Serilog.Events;

namespace MailService.Api.Infrastructure;

public static class LocalFileLogging
{
    /// <summary>
    /// Creates the Serilog logger used for local diagnostics regardless of remote telemetry configuration.
    /// </summary>
    /// <param name="environment">Host environment used to place log files under the app content root.</param>
    /// <returns>Configured Serilog logger.</returns>
    public static Serilog.ILogger CreateLogger(IHostEnvironment environment)
    {
        var logDirectory = Path.Combine(environment.ContentRootPath, "logs");
        var logFilePath = Path.Combine(logDirectory, "mailservice-.log");

        return new LoggerConfiguration()
            .MinimumLevel.Information()
            // Reason: reduce framework noise in local rolling files while keeping application logs at Information.
            .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("Application", environment.ApplicationName)
            .Enrich.WithProperty("Environment", environment.EnvironmentName)
            .WriteTo.Console()
            .WriteTo.File(
                logFilePath,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                rollOnFileSizeLimit: true,
                shared: true,
                flushToDiskInterval: TimeSpan.FromSeconds(1))
            .CreateLogger();
    }
}
