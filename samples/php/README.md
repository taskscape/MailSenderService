# PHP mail sender samples

| File | Purpose |
|---|---|
| [send-email.php](send-email.php) | Command-line client for PHP 8.1 or later. |
| [contact-form.php](contact-form.php) | Handler for a website's contact form, for PHP 8.2 or later with the curl and mbstring extensions. |

## Contact form

The handler reads the fields `name`, `email`, `subject` (optional) and `message`, and answers `{"response":"success"}` or `{"response":"error","errorMessage":"..."}`.

It uses the service differently from the command-line client:

- **It does not wait for delivery.** With `Prefer: respond-async` the visitor gets an answer as soon as the message is stored. If delivery fails later, only the service log and `GET /api/mail/messages/{id}` show it.
- **The `Idempotency-Key` is a hash of the message.** Sending the same form twice within 72 hours produces one email.
- **Problems are logged with `code` and `traceId`,** and the visitor sees a general message.

Set `MAILSERVICE_API_KEY`, `MAILSERVICE_FROM` and `CONTACT_RECIPIENT` for the web server's PHP process, for example as environment variables of the FastCGI application in IIS. `MAILSERVICE_URL` is optional. `MAILSERVICE_API_KEY` is the key that the service has in its variable `MAIL_SENDER_API_KEY`.

The sample has no protection against spam. Add a captcha or a similar check before you publish a form.

## Command-line client

The PHP installation it was written for has no cURL or OpenSSL extension, so it calls the `curl.exe` that comes with Windows (curl 7.84 or later). The headers, including the API key, and the message are passed in temporary files that are deleted afterwards, because command lines are visible to other users of the computer. If your PHP has the cURL extension, use that instead.

### Settings

| Environment variable | Required | Description |
|---|---|---|
| `MAILSERVICE_API_KEY` | Yes | The API key of the service. Keep it out of source control. |
| `MAILSERVICE_FROM` | No | Sender address. Default: `donotreply@taskbeat.com`. |
| `MAILSERVICE_URL` | No | Address of the service. Default: `https://mailservice.taskscape.com`. |

```powershell
$env:MAILSERVICE_API_KEY = "your-api-key"
```

### Usage

Run these commands from the repository root:

```powershell
# Send and wait for the result
C:\Tools\PHP\php.exe .\samples\php\send-email.php recipient@example.com "Subject" "Message body"

# Several recipients: each one gets a separate email
C:\Tools\PHP\php.exe .\samples\php\send-email.php "a@example.com,b@example.com" "Subject" "Message body"

# Do not wait; look up the result later with the printed id
C:\Tools\PHP\php.exe .\samples\php\send-email.php --async recipient@example.com "Subject" "Message body"
C:\Tools\PHP\php.exe .\samples\php\send-email.php --status 0c0f3f0e-6a53-4d0c-8f43-0f8f5a1f6f0b

# Print the request without sending it
C:\Tools\PHP\php.exe .\samples\php\send-email.php --dry-run recipient@example.com "Subject" "Message body"
```

The exit code is `0` when the email was sent or accepted, and not `0` when any recipient did not get it.

See [the samples overview](../README.md) for what your own client should do.
