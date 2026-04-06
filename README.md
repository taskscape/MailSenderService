# MailService

This directory contains:

- `EmailNotificationService.cs`: a copy of the mail-sending logic extracted from `C:\Projects\RemoteBackup`.
- A new REST mail service implementation created in `C:\Projects\MailServicePlease\MailService.Api`.

## How the REST service works

The API exposes one endpoint:

- `POST /api/mail/send`

Each request must include:

- `apiKey`: API key that must match `MAIL_API_KEY` in `.env`
- `fromEmail`: sender e-mail address that must exist in SMTP mappings
- `toEmails`: list of recipient addresses
- `subject`: mail subject
- `plainTextBody` or `htmlBody`: at least one must be present

The service validates:

1. API key
2. Sender (`fromEmail`) exists in `SMTP_CONFIG_JSON`
3. Request payload contains required fields

If valid, it selects SMTP configuration for the sender and sends the message through that SMTP server using MailKit.

## Configuration (.env)

File path:

- `C:\Projects\MailServicePlease\MailService.Api\.env`

Required variables:

- `MAIL_API_KEY`
- `SMTP_CONFIG_JSON` (JSON object keyed by sender e-mail)

Example:

```env
MAIL_API_KEY=replace_with_strong_secret_key
SMTP_CONFIG_JSON={"noreply@example.com":{"host":"smtp.example.com","port":587,"enableSsl":true,"username":"smtp-user","password":"smtp-password","fromName":"Mail Service","fromEmail":"noreply@example.com"}}
```

## Run

```powershell
cd C:\Projects\MailServicePlease\MailService.Api
dotnet run
```

## Example request

```json
{
  "apiKey": "replace_with_strong_secret_key",
  "fromEmail": "noreply@example.com",
  "toEmails": ["recipient@example.com"],
  "subject": "Test message",
  "plainTextBody": "Hello from MailService."
}
```
