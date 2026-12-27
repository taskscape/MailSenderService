using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Text.Json;

const string apiKeyVariable = "MAILSERVICE_API_KEY";
const int maxAttempts = 3;
const string usage = """
    Usage:
      dotnet run -- [--dry-run] [--async] <recipient[,recipient...]> <subject> <message>
      dotnet run -- --status <message id>
    """;

var baseUrl = (Environment.GetEnvironmentVariable("MAILSERVICE_URL") ?? "https://mailservice.taskscape.com").TrimEnd('/');
var fromEmail = Environment.GetEnvironmentVariable("MAILSERVICE_FROM") ?? "donotreply@taskbeat.com";
var maxRetryDelay = TimeSpan.FromMinutes(1);

try
{
    var arguments = args.ToList();
    var dryRun = arguments.Remove("--dry-run");
    var respondAsync = arguments.Remove("--async");

    if (arguments is ["--status", var messageId])
    {
        using var statusClient = CreateClient();
        using var response = await statusClient.GetAsync($"{baseUrl}/api/mail/messages/{Uri.EscapeDataString(messageId)}");
        return await ShowResultAsync(response);
    }

    if (arguments is not [var recipientList, var subject, var message])
    {
        throw new InvalidOperationException(usage);
    }

    var toEmails = recipientList.Split(',', StringSplitOptions.TrimEntries);
    foreach (var recipient in toEmails)
    {
        if (!MailAddress.TryCreate(recipient, out var address) || address.Address != recipient)
        {
            throw new InvalidOperationException($"Recipient is not a valid email address: {recipient}");
        }
    }

    if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(message))
    {
        throw new InvalidOperationException("Subject and message must not be empty.");
    }

    // Every recipient receives a separate email and does not see the others.
    var payload = new { fromEmail, toEmails, subject, messageType = "PlainText", plainTextBody = message };

    if (dryRun)
    {
        Console.WriteLine($"Prepared request for {baseUrl}/api/mail/send:");
        Console.WriteLine(JsonSerializer.Serialize(payload));
        return 0;
    }

    using var client = CreateClient();
    using var result = await SendAsync(client, payload, respondAsync);
    return await ShowResultAsync(result);
}
catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}
catch (TaskCanceledException)
{
    Console.Error.WriteLine("The service did not answer in time.");
    return 1;
}

static HttpClient CreateClient()
{
    var apiKey = Environment.GetEnvironmentVariable(apiKeyVariable);
    if (string.IsNullOrWhiteSpace(apiKey))
    {
        throw new InvalidOperationException($"Set the environment variable {apiKeyVariable} to your API key.");
    }

    // The timeout must be longer than the 25 seconds the service waits before it answers 202.
    var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    client.DefaultRequestHeaders.Add("X-Api-Key", apiKey.Trim());
    return client;
}

async Task<HttpResponseMessage> SendAsync(HttpClient client, object payload, bool respondAsync)
{
    // Created once and repeated with every attempt: the service never sends the message twice.
    // In an application, derive it from your own data, for example "order-4711-confirmation".
    var idempotencyKey = Guid.NewGuid().ToString();

    for (var attempt = 1; ; attempt++)
    {
        var delay = TimeSpan.FromSeconds(Math.Pow(2, attempt));
        string problem;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/mail/send") { Content = JsonContent.Create(payload) };
            request.Headers.Add("Idempotency-Key", idempotencyKey);
            if (respondAsync)
            {
                request.Headers.Add("Prefer", "respond-async");
            }

            var response = await client.SendAsync(request);
            // The service adds Retry-After exactly when it did not accept the message and a repeat makes sense.
            if (response.Headers.RetryAfter is not { } retryAfter)
            {
                return response;
            }

            problem = $"HTTP {(int)response.StatusCode}";
            delay = retryAfter.Delta ?? delay;
            response.Dispose();
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            // No answer: the message may have been accepted, which is why the Idempotency-Key matters.
            problem = exception.Message;
        }

        if (attempt == maxAttempts)
        {
            throw new InvalidOperationException($"The service could not be used after {maxAttempts} attempts: {problem}");
        }

        delay = delay < maxRetryDelay ? delay : maxRetryDelay;
        Console.Error.WriteLine(string.Create(
            CultureInfo.InvariantCulture, $"Attempt {attempt} failed ({problem}). Trying again in {delay.TotalSeconds:F0} s."));
        await Task.Delay(delay);
    }
}

static async Task<int> ShowResultAsync(HttpResponseMessage response)
{
    Answer answer;
    try
    {
        answer = (await response.Content.ReadFromJsonAsync<Answer>())!;
    }
    catch (Exception exception) when (exception is JsonException or NotSupportedException)
    {
        throw new InvalidOperationException($"The service returned HTTP {(int)response.StatusCode} with an unexpected body.");
    }

    // 200: sent to everyone. 202: stored, delivery continues. 207: sent to some recipients only.
    if (response.IsSuccessStatusCode)
    {
        Console.WriteLine($"{answer.Message} Message id: {answer.Id}");
    }
    else
    {
        // "code" is stable and meant for programs; "traceId" helps support to find the request.
        Console.Error.WriteLine($"HTTP {(int)response.StatusCode} {answer.Code}: {answer.Detail} (trace {answer.TraceId})");
    }

    foreach (var recipient in answer.Recipients ?? [])
    {
        var reason = string.Join(" - ", new[] { recipient.Code, recipient.Detail }.Where(text => text is not null));
        Console.WriteLine($"  {recipient.Email}: {recipient.Status}{(reason.Length > 0 ? $" ({reason})" : "")}");
    }

    if (response.StatusCode == HttpStatusCode.Accepted)
    {
        Console.WriteLine($"Do not send it again. Check it with: --status {answer.Id}");
    }

    return response.IsSuccessStatusCode && answer.Status is JsonElement { ValueKind: JsonValueKind.String } status &&
        status.GetString() is "Sent" or "Pending" ? 0 : 1;
}

/// <summary>
/// Fields of successful answers and of errors. "status" is a word in the former and the HTTP code in the latter.
/// </summary>
internal sealed record Answer(
    string? Message,
    Guid? Id,
    JsonElement? Status,
    IReadOnlyList<Recipient>? Recipients,
    string? Code,
    string? Detail,
    string? TraceId);

internal sealed record Recipient(string Email, string Status, string? Code, string? Detail);
