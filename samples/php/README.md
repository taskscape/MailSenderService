# PHP mail sender sample

`send-email.php` sends a plain-text message through `MailSenderService` at
`https://mailservice.taskscape.com/api/mail/send`. It is preconfigured to send
from `donotreply@taskbeat.com`.

Run it with the requested PHP runtime:

```powershell
C:\Tools\PHP\php.exe .\samples\php\send-email.php recipient@example.com "Subject" "Message body"
```

To inspect the request without contacting the service, add `--dry-run` before
the recipient:

```powershell
C:\Tools\PHP\php.exe .\samples\php\send-email.php --dry-run recipient@example.com "Subject" "Message body"
```

The supplied PHP installation does not include the PHP cURL or OpenSSL
extensions. The sample therefore uses the Windows-provided `curl.exe` for the
HTTPS request; its JSON payload is stored in a temporary file so the API key is
not passed on the command line.
