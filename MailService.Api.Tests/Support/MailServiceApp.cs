using System.Net.Http.Json;
using System.Text.Json;
using MailService.Api.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace MailService.Api.Tests.Support;

/// <summary>
/// Runs the real application on a temporary data directory.
/// </summary>
public sealed class MailServiceApp : IAsyncDisposable
{
    public const string ApiKey = "test-api-key-with-at-least-32-characters";
    public const string Sender = "noreply@sender.test";
    public const string SecondSender = "second@sender.test";

    // The service reads the key from the environment, which all tests in this process share.
    static MailServiceApp() => System.Environment.SetEnvironmentVariable(MailService.Api.Configuration.ApiKey.VariableName, ApiKey);

    private readonly Dictionary<string, string> settings = new(StringComparer.Ordinal);
    private readonly bool ownsDirectory;
    private WebApplicationFactory<Program>? factory;

    private MailServiceApp(string dataDirectory, bool ownsDirectory)
    {
        DataDirectory = dataDirectory;
        this.ownsDirectory = ownsDirectory;
        settings["MailService:DataDirectory"] = dataDirectory;
        settings["MailService:AttemptTimeoutSeconds"] = "3";
        settings["MailService:SynchronousWaitSeconds"] = "10";
    }

    public string DataDirectory { get; }

    public string EnvFile => Path.Combine(DataDirectory, ".env");

    public string Environment { get; init; } = "Production";

    public static string CreateTemporaryDirectory() => Directory.CreateTempSubdirectory("mailservice-test-").FullName;

    public static MailServiceApp WithSmtp(int smtpPort, string? existingDataDirectory = null, string environment = "Production")
    {
        var app = new MailServiceApp(existingDataDirectory ?? CreateTemporaryDirectory(), existingDataDirectory is null) { Environment = environment };
        app.WriteSenders(SmtpSenders(smtpPort));
        return app;
    }

    public static MailServiceApp WithAzure(string endpoint)
    {
        var app = new MailServiceApp(CreateTemporaryDirectory(), ownsDirectory: true);
        app.WriteSenders(new Dictionary<string, object>
        {
            [Sender] = new
            {
                provider = "AzureEmailCommunicationService",
                azureEmailCommunicationService = new { connectionString = $"endpoint={endpoint};accesskey=c2VjcmV0" }
            }
        });
        return app;
    }

    public static Dictionary<string, object> SmtpSenders(int port)
    {
        object Smtp() => new
        {
            provider = "Smtp",
            fromName = "Sender",
            smtp = new { host = "127.0.0.1", port, enableSsl = false, username = "user", password = "password" }
        };
        return new() { [Sender] = Smtp(), [SecondSender] = Smtp() };
    }

    public MailServiceApp With(string setting, string value)
    {
        settings[$"MailService:{setting}"] = value;
        return this;
    }

    public void WriteSenders(object senders) =>
        File.WriteAllText(EnvFile, $"MAIL_SENDER_CONFIG_JSON={JsonSerializer.Serialize(senders)}{System.Environment.NewLine}");

    public HttpClient CreateClient(string? apiKey = ApiKey, string scheme = "https")
    {
        factory ??= new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment(Environment);
            foreach (var (name, value) in settings)
            {
                host.UseSetting(name, value);
            }
        });
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri($"{scheme}://localhost") });
        if (apiKey is not null)
        {
            client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        }

        return client;
    }

    public string ReadLog()
    {
        var log = new System.Text.StringBuilder();
        foreach (var file in Directory.GetFiles(Path.Combine(DataDirectory, "logs")))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            log.Append(reader.ReadToEnd());
        }

        return log.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        if (factory is not null)
        {
            await factory.DisposeAsync();
        }

        if (ownsDirectory)
        {
            await DeleteDirectoryAsync(DataDirectory);
        }
    }

    /// <summary>
    /// Waits for files that are still open: the stopped application closes its log slightly later, and Windows
    /// does not delete open files.
    /// </summary>
    public static async Task DeleteDirectoryAsync(string directory)
    {
        for (var attempt = 1; ; attempt++)
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(directory, recursive: true);
                return;
            }
            catch (Exception ex) when (attempt < 100 && ex is (IOException or UnauthorizedAccessException))
            {
                await Task.Delay(100);
            }
        }
    }
}

public static class MailClientExtensions
{
    public static Task<HttpResponseMessage> SendMailAsync(
        this HttpClient client,
        string[]? to = null,
        string subject = "Subject",
        string from = MailServiceApp.Sender,
        string? idempotencyKey = null,
        bool respondAsync = false,
        string? bodyKey = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/mail/send")
        {
            Content = JsonContent.Create(new
            {
                apiKey = bodyKey,
                fromEmail = from,
                toEmails = to ?? ["recipient@example.com"],
                subject,
                messageType = "PlainText",
                plainTextBody = "Hello"
            })
        };
        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        if (respondAsync)
        {
            request.Headers.Add("Prefer", "respond-async");
        }

        return client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    public static async Task<MessageResponse> ReadMessageAsync(this HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<MessageResponse>(TestContext.Current.CancellationToken))!;

    public static async Task<string?> ReadCodeAsync(this HttpResponseMessage response)
    {
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Matches("^[0-9a-f]{32}$", problem.RootElement.GetProperty("traceId").GetString());
        return problem.RootElement.GetProperty("code").GetString();
    }

    public static async Task<MessageResponse> WaitForStatusAsync(this HttpClient client, Guid id, Func<MessageResponse, bool> condition, int seconds = 15)
    {
        for (var remaining = seconds * 10; ; remaining--)
        {
            var response = await client.GetAsync($"/api/mail/messages/{id}", TestContext.Current.CancellationToken);
            var message = await response.ReadMessageAsync();
            if (condition(message))
            {
                return message;
            }

            Assert.True(remaining > 0, $"Status stayed {message}: {string.Join(", ", message.Recipients)}");
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }
}
