using System.Diagnostics;

namespace MailService.Api.Infrastructure;

/// <summary>
/// Records startup failures in the Windows Event Log, because file logging may be exactly what is broken.
/// </summary>
public static class StartupFailureLog
{
    // This source exists on every machine with .NET; registering our own would need administrator rights.
    private const string ExistingEventSource = ".NET Runtime";
    private const int EventId = 1000;
    private const int MaxMessageLength = 30_000;

    public static void Write(Exception exception)
    {
        Console.Error.WriteLine(exception);

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var message = $"MailService.Api failed to start or stopped unexpectedly.{Environment.NewLine}{exception}";
            EventLog.WriteEntry(
                ExistingEventSource,
                message.Length > MaxMessageLength ? message[..MaxMessageLength] : message,
                EventLogEntryType.Error,
                EventId);
        }
        catch (Exception ex)
        {
            // Nothing else is left to report to, and the original exception must stay the visible one.
            Console.Error.WriteLine($"Could not write to the Windows Event Log: {ex.Message}");
        }
    }
}
