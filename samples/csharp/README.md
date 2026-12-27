# C# mail sender sample

A .NET 10 command-line client without extra packages.

## Settings

| Environment variable | Required | Description |
|---|---|---|
| `MAILSERVICE_API_KEY` | Yes | The API key of the service. Keep it out of source control. |
| `MAILSERVICE_FROM` | No | Sender address. Default: `donotreply@taskbeat.com`. |
| `MAILSERVICE_URL` | No | Address of the service. Default: `https://mailservice.taskscape.com`. |

```powershell
$env:MAILSERVICE_API_KEY = "your-api-key"
```

## Usage

Run these commands from the repository root:

```powershell
# Send and wait for the result
dotnet run --project .\samples\csharp\MailService.SampleSender.csproj -- recipient@example.com "Subject" "Message body"

# Several recipients: each one gets a separate email
dotnet run --project .\samples\csharp\MailService.SampleSender.csproj -- "a@example.com,b@example.com" "Subject" "Message body"

# Do not wait; look up the result later with the printed id
dotnet run --project .\samples\csharp\MailService.SampleSender.csproj -- --async recipient@example.com "Subject" "Message body"
dotnet run --project .\samples\csharp\MailService.SampleSender.csproj -- --status 0c0f3f0e-6a53-4d0c-8f43-0f8f5a1f6f0b

# Print the request without sending it
dotnet run --project .\samples\csharp\MailService.SampleSender.csproj -- --dry-run recipient@example.com "Subject" "Message body"
```

The exit code is `0` when the email was sent or accepted, and not `0` when any recipient did not get it.

See [the samples overview](../README.md) for what your own client should do.
