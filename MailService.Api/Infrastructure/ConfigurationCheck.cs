using MailService.Api.Configuration;

namespace MailService.Api.Infrastructure;

/// <summary>
/// The "check-configuration" command: validates .env and the data directory without starting the service or sending mail.
/// </summary>
public static class ConfigurationCheck
{
    public const string Command = "check-configuration";

    /// <returns>Process exit code; zero when the service can start with this configuration.</returns>
    public static int Run(DataDirectory dataDirectory)
    {
        try
        {
            var secrets = EnvFileReader.Load(dataDirectory.EnvFile);
            foreach (var warning in secrets.Warnings)
            {
                Console.WriteLine($"Warning: {warning}");
            }

            Console.WriteLine($"Configuration in {dataDirectory.EnvFile} is valid: {secrets.SenderByEmail.Count} senders.");
            return 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"The configuration is not valid: {ex.Message}");
            return 1;
        }
    }
}
