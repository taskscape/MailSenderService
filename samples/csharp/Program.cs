using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Text;
using System.Text.Json;

const string endpoint = "https://mailservice.taskscape.com/api/mail/send";
const string fromEmail = "donotreply@taskbeat.com";
const string apiKey = "";

var arguments = args.ToList();
var dryRun = arguments.Remove("--dry-run");

if (arguments.Count != 3)
{
    Console.Error.WriteLine("Usage: dotnet run -- [--dry-run] <recipient> <subject> <message>");
    return 1;
}

var recipient = arguments[0];
var subject = arguments[1];
var message = arguments[2];

try
{
    if (new MailAddress(recipient).Address != recipient)
    {
        throw new FormatException();
    }
}
catch (FormatException)
{
    Console.Error.WriteLine($"Recipient is not a valid email address: {recipient}");
    return 1;
}

if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(message))
{
    Console.Error.WriteLine("Subject and message must not be empty.");
    return 1;
}

var payload = new
{
    apiKey,
    fromEmail,
    toEmails = new[] { recipient },
    subject,
    messageType = "PlainText",
    plainTextBody = message,
};
var payloadJson = JsonSerializer.Serialize(payload);

if (dryRun)
{
    Console.WriteLine($"Prepared request for {endpoint}:");
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        apiKey = "[redacted]",
        fromEmail,
        toEmails = new[] { recipient },
        subject,
        messageType = "PlainText",
        plainTextBody = message,
    }));
    return 0;
}

using var client = new HttpClient();
using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
{
    Content = new StringContent(payloadJson, Encoding.UTF8, "application/json"),
};
request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

try
{
    using var response = await client.SendAsync(request);
    var responseBody = await response.Content.ReadAsStringAsync();

    if (response.StatusCode is < HttpStatusCode.OK or >= HttpStatusCode.MultipleChoices)
    {
        Console.Error.WriteLine($"MailSenderService returned HTTP {(int)response.StatusCode}: {responseBody}");
        return 1;
    }

    Console.WriteLine($"Email accepted by MailSenderService (HTTP {(int)response.StatusCode}).");
    Console.WriteLine(responseBody);
    return 0;
}
catch (HttpRequestException exception)
{
    Console.Error.WriteLine($"The request could not be sent: {exception.Message}");
    return 1;
}
