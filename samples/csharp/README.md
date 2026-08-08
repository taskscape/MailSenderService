# C# mail sender sample

`MailService.SampleSender.csproj` is a .NET 10 command-line client that sends a
plain-text message through `MailSenderService` at
`https://mailservice.taskscape.com/api/mail/send`. It is preconfigured to send
from `donotreply@taskbeat.com`.

Run it from the repository root:

```powershell
dotnet run --project .\samples\csharp\MailService.SampleSender.csproj -- recipient@example.com "Subject" "Message body"
```

Add `--dry-run` before the recipient to print the request shape without
contacting the service. The printed API key is redacted.
