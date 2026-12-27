# MailService

**MailService.Api** is a small ASP.NET Core service that sends e-mail for other applications. Callers name a configured sender address; provider credentials stay on the server.

- [How it works](#how-it-works)
- [Using the API](#using-the-api)
- [API key](#api-key)
- [Configuration](#configuration)
- [Operation](#operation)
- [Development](#development)
- [Host on IIS](#host-on-iis-windows)
- [Upgrading from the first version](#upgrading-from-the-first-version)

## How it works

1. A client sends a `POST` to `/api/mail/send` with its API key.
2. The service checks the key, the sender and the message, and stores the message in a local SQLite database, the **outbox**.
3. A background worker sends one separate e-mail to each recipient through the provider configured for the sender: **SMTP**, **Amazon SES** or **Azure Email Communication Service**.
4. By default the caller waits for the result. If it takes longer than 25 seconds, the caller gets `202` and delivery continues.

Messages survive restarts and provider outages. Message contents are removed from the outbox as soon as every recipient has a final result.

### Retries

The outbox is the only place that repeats a delivery:

| Situation | What happens |
|---|---|
| Temporary failure: no connection, SMTP 4xx, throttling, HTTP 408, 429 or 5xx | Retried after 1, 2, 4, ... seconds, up to every 15 minutes, for 24 hours. A provider's `Retry-After` is respected. |
| Rejected recipient or message | Not retried. |
| Wrong credentials or provider settings | Fails at once when the caller waits. Retried for background messages, so that an expired password does not lose mail. |
| Connection lost while the provider was receiving the message | **Not retried**, because the message may have been sent. The result is `Unknown`. |

After repeated failures, a sender is paused for 30 seconds at a time instead of contacting an unavailable server for every message.

## Using the API

### `POST /api/mail/send`

```http
POST /api/mail/send
Content-Type: application/json
X-Api-Key: your-api-key
Idempotency-Key: webshop-order-4711-confirmation

{
  "fromEmail": "noreply@example.com",
  "toEmails": ["recipient@example.com"],
  "subject": "Test message",
  "messageType": "Both",
  "plainTextBody": "Hello from MailService.",
  "htmlBody": "<p>Hello from MailService.</p>"
}
```

| Header | Required | Description |
|---|---|---|
| `X-Api-Key` | Yes | The [API key](#api-key). `Authorization: Bearer <key>` works too. |
| `Idempotency-Key` | Recommended | Any text of up to 200 characters that identifies this message. Applications share these keys, so start them with the name of your application. Repeating a request with the same key returns the first result and never sends the message again. Keys are remembered for 72 hours. |
| `Prefer: respond-async` | No | Return `202` immediately instead of waiting for the result. |

| Field | Required | Description |
|---|---|---|
| `fromEmail` | Yes | A sender from `MAIL_SENDER_CONFIG_JSON`. |
| `toEmails` | Yes | Up to 50 addresses. Each one gets a separate e-mail and does not see the others. Duplicates are removed. |
| `subject` | Yes | Subject line. |
| `messageType` | Yes | `PlainText`, `Html` or `Both`. |
| `plainTextBody`, `htmlBody` | Depends | Required according to `messageType`. A body that was not requested is ignored. |

With `Both`, the e-mail contains the two bodies as alternatives and the recipient's program shows one of them. Treat them as **the same content in two formats**.

### Responses

| Status | Meaning | Repeat the request? |
|---|---|---|
| `200` | Accepted by the provider for every recipient. | No |
| `202` | Stored; delivery continues. `Location` points to the status. | No |
| `207` | Sent to some recipients only. **Check `recipients`.** | Only for the failed ones |
| `400`, `415` | The request is invalid. | After correcting it |
| `401`, `403` | Wrong key, or plain HTTP. | After correcting it |
| `409` | The `Idempotency-Key` was used for a different message. | With a new key |
| `413` | The request is larger than 10 MB. | No |
| `422` | The provider rejected the recipient or message. | No |
| `429` | Too many recipients per minute, or too many failed logins. | After `Retry-After` |
| `502` | The provider refused the server's credentials or settings. | After the operator has corrected them |
| `503` | The message was **not** accepted: the queue is full or storage failed. | After `Retry-After` |
| `504` | `outcome_unknown`: the provider did not confirm the message. | Only if a duplicate is acceptable |

Successful responses describe every recipient:

```json
{
  "message": "Mail sent successfully.",
  "id": "0c0f3f0e-6a53-4d0c-8f43-0f8f5a1f6f0b",
  "status": "Sent",
  "createdAt": "2027-01-04T09:30:00.000+00:00",
  "recipients": [
    {
      "email": "recipient@example.com",
      "status": "Sent",
      "code": null,
      "detail": null,
      "providerReference": "2.0.0 Ok: queued as 4F2A91C0",
      "attempts": 1,
      "nextAttemptAt": null
    }
  ]
}
```

`status` is `Sent`, `Pending`, `PartiallySent` or `NotSent`. A recipient is `Sent`, `Pending`, `Failed`, `Unknown` or `Expired`.

Errors use the `application/problem+json` format. Use `code` in programs, and quote `traceId` when asking for support:

```json
{ "title": "Bad Request", "status": 400, "detail": "Field 'subject' is required.", "code": "subject_required", "traceId": "4bf92f35..." }
```

### `GET /api/mail/messages/{id}`

Returns the same description for an earlier message. Results are kept for 72 hours.

### Client examples

The [samples](samples/README.md) contain ready-to-run command-line clients in C#, PHP and Python, with safe repeats and status queries, and a checklist for existing clients.

Minimal C# example:

```csharp
using var client = new HttpClient { BaseAddress = new Uri("https://mail.example.com"), Timeout = TimeSpan.FromSeconds(60) };
client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

using var request = new HttpRequestMessage(HttpMethod.Post, "/api/mail/send")
{
    Content = JsonContent.Create(new
    {
        fromEmail = "noreply@example.com",
        toEmails = new[] { "recipient@example.com" },
        subject = "Test message",
        messageType = "PlainText",
        plainTextBody = "Hello from MailService.",
    }),
};
request.Headers.Add("Idempotency-Key", $"webshop-order-{orderId}-confirmation");

using var response = await client.SendAsync(request);
response.EnsureSuccessStatusCode(); // 207 is a success status too: check "recipients" when sending to several addresses.
```

## API key

The service accepts **one key**, which all applications share. It is read at startup from the environment variable `MAIL_SENDER_API_KEY`, and only from there. Without it the service does not start.

- **On IIS**, set it for the application pool only: open **IIS Manager**, select the server, then **Configuration Editor**, section `system.applicationHost/applicationPools`, choose the pool and add `MAIL_SENDER_API_KEY` to its `environmentVariables`. The [deployment script](deploy/README.md) asks for the key and does this for you.
- **During development**, `dotnet run` and Visual Studio use `local-development-key-0001` from `Properties/launchSettings.json`.

Use at least 32 random characters. The minimum is 10, without spaces. This creates a suitable key:

```powershell
[guid]::NewGuid().ToString("N") + [guid]::NewGuid().ToString("N")
```

**Changing the key** means changing it in the service and in every application at the same time. In between, applications get `401`. Because the key is shared, the log identifies callers by their address only, and a leaked key can use every configured sender.

## Configuration

### Data directory

Everything the service writes, and everything secret, is in one folder:

| File | Content |
|---|---|
| `.env` | Senders, provider credentials and telemetry. Copy [.env.example](MailService.Api/.env.example) to start. |
| `outbox.db*` | Messages waiting to be sent, and recent results. |
| `logs/` | Log files. |

The default is the application folder. The installer uses `C:\ProgramData\Taskscape\MailService` and restricts access to administrators and the application pool. Set `MailService:DataDirectory` to change it. The account running the service needs **Modify** permission; startup stops with a clear message if it is missing.

Changes to `.env` apply within a few seconds. If a changed file is invalid, the error is logged and the previous configuration stays active. Telemetry settings and the API key require a restart.

### Service settings

These settings are in the `MailService` section of `appsettings.json`. To change them, add them to `appsettings.Production.json` or set environment variables such as `MailService__MaxRecipients`.

| Setting | Default | Description |
|---|---|---|
| `DataDirectory` | application folder | See above. |
| `RequireHttps` | `true` | Rejects API calls over plain HTTP. Always off in Development. |
| `TrustedProxies` | none | IP addresses of reverse proxies that end HTTPS in front of the service. Needed for `RequireHttps` and for correct client addresses in that case. Not needed for IIS itself. |
| `AllowApiKeyInBody` | `true` | Accepts the older `apiKey` body field. Turn it off once the log no longer reports applications that use it. |
| `MaxRequestBodyBytes` | 10 MB | Request size limit. |
| `MaxRecipients` | 50 | Recipients per request. |
| `MaxRecipientsPerMinute` | 600 | Rate limit for all applications together. |
| `MaxFailedLoginsPerAddressPerMinute` | 20 | Failed logins from one address before it gets `429`. Requests with the right key keep working. |
| `SynchronousWaitSeconds` | 25 | How long a caller waits before getting `202`. |
| `AttemptTimeoutSeconds` | 60 | Time limit for one delivery attempt. |
| `MaxConcurrentDeliveries` | 8 | Deliveries at the same time. |
| `MaxPendingDeliveries` | 10000 | Queue size; further messages get `503`. |
| `RetryWindowHours` | 24 | How long temporary failures are retried. |
| `RetentionHours` | 72 | How long results and idempotency keys are kept. At least 24. |

### `.env` parameters

The reader is line-based, so keep `MAIL_SENDER_CONFIG_JSON` on one physical line. Every value can also be a process environment variable; a value in `.env` wins. The API key does not belong in this file.

| Parameter | Required | Description |
|---|---|---|
| `MAIL_SENDER_CONFIG_JSON` | Yes | JSON object keyed by allowed sender address. |
| `APPLICATIONINSIGHTS_CONNECTION_STRING` | No | Sends traces, metrics and logs to Azure Application Insights. |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | No | Sends traces and metrics to an OpenTelemetry collector. |
| `OTEL_EXPORTER_OTLP_PROTOCOL` | No | `grpc` (default) or `http/protobuf`. For HTTP, use the collector's base address, usually port 4318. |
| `ZIPKIN_ENDPOINT` or `OTEL_EXPORTER_ZIPKIN_ENDPOINT` | No | Deprecated. Sends traces to Zipkin. |

Only one remote destination is used, in the order of the table. Local log files are always written.

### Sender configuration parameters

`MAIL_SENDER_CONFIG_JSON` must be a JSON object where each property name is a sender e-mail address that callers are allowed to use in `fromEmail`.

Each sender object accepts:

| Property | Required | Description |
|----------|----------|-------------|
| `provider` | Yes | One of `Smtp`, `AmazonSes`, or `AzureEmailCommunicationService`. |
| `fromName` | No | Display name for SMTP and Amazon SES. Azure takes the display name from the sender resource. |
| `smtp` | Only for `Smtp` | SMTP provider settings. Must be the only provider block when `provider` is `Smtp`. |
| `amazonSes` | Only for `AmazonSes` | Amazon SES provider settings. Must be the only provider block when `provider` is `AmazonSes`. |
| `azureEmailCommunicationService` | Only for `AzureEmailCommunicationService` | Azure Email Communication Service provider settings. Must be the only provider block when `provider` is `AzureEmailCommunicationService`. |

Every sender must have exactly one provider block. Unknown or misspelt property names stop the startup, because an ignored `username` would otherwise send mail without logging in.

SMTP provider fields:

| Property | Required | Default | Description |
|----------|----------|---------|-------------|
| `host` | Yes | None | SMTP host name or IP address. |
| `port` | No | `587` | SMTP port from `1` to `65535`. |
| `enableSsl` | No | `true` | Enables TLS/SSL behavior for the SMTP connection. |
| `username` | No | None | SMTP username. Must be provided together with `password` when authentication is required. |
| `password` | No | None | SMTP password. Must be provided together with `username`. |

Amazon SES provider fields:

| Property | Required | Description |
|----------|----------|-------------|
| `region` | Yes | AWS region system name, for example `us-east-1`. |
| `accessKeyId` | No | Optional AWS access key id. If omitted, the AWS SDK default credential chain is used. |
| `secretAccessKey` | No | Optional AWS secret access key. Required when `accessKeyId` is supplied. |
| `sessionToken` | No | Optional session token for temporary AWS credentials. Requires `accessKeyId` and `secretAccessKey`. |

Azure Email Communication Service provider fields:

> **Deprecated.** Microsoft [retires Azure Communication Services, including Email](https://learn.microsoft.com/azure/communication-services/whats-new), on 30 September 2028. Do not use it for new senders. The service logs a warning at startup for every sender that still uses it.


| Property | Required | Description |
|----------|----------|-------------|
| `connectionString` | Yes | Azure Communication Services connection string. Startup validates the SDK connection string shape without contacting Azure. |

### Sample `.env` file with all providers

This sample configures three allowed sender addresses, one for each supported provider. It also configures Application Insights. The commented OTLP line can be used when Application Insights is omitted.

```env
# MailService.Api/.env
APPLICATIONINSIGHTS_CONNECTION_STRING=InstrumentationKey=00000000-0000-0000-0000-000000000000;IngestionEndpoint=https://example.in.applicationinsights.azure.com/
# OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317
MAIL_SENDER_CONFIG_JSON={"smtp@example.com":{"provider":"Smtp","fromName":"Mail Service","smtp":{"host":"smtp.example.com","port":587,"enableSsl":true,"username":"smtp-user","password":"smtp-password"}},"ses@example.com":{"provider":"AmazonSes","amazonSes":{"region":"us-east-1","accessKeyId":"optional-access-key","secretAccessKey":"optional-secret-key"}},"azure@example.com":{"provider":"AzureEmailCommunicationService","azureEmailCommunicationService":{"connectionString":"endpoint=https://example.communication.azure.com/;accesskey=replace_with_access_key"}}}
```

The same `MAIL_SENDER_CONFIG_JSON` value shown as formatted JSON:

```json
{
  "smtp@example.com": {
    "provider": "Smtp",
    "fromName": "Mail Service",
    "smtp": {
      "host": "smtp.example.com",
      "port": 587,
      "enableSsl": true,
      "username": "smtp-user",
      "password": "smtp-password"
    }
  },
  "ses@example.com": {
    "provider": "AmazonSes",
    "amazonSes": {
      "region": "us-east-1",
      "accessKeyId": "optional-access-key",
      "secretAccessKey": "optional-secret-key",
      "sessionToken": "optional-session-token"
    }
  },
  "azure@example.com": {
    "provider": "AzureEmailCommunicationService",
    "azureEmailCommunicationService": {
      "connectionString": "endpoint=https://example.communication.azure.com/;accesskey=replace_with_access_key"
    }
  }
}
```

Amazon SES credentials are optional in `MAIL_SENDER_CONFIG_JSON`. If `accessKeyId` and `secretAccessKey` are omitted, the AWS SDK uses its default credential chain, which is useful for hosted environments that rely on IAM roles. If one of those values is present, both must be present. `sessionToken` can also be supplied for temporary AWS credentials.

Startup stops with an explanation when the configuration is missing or invalid.

### SMTP-only `.env`

```env
MAIL_SENDER_CONFIG_JSON={"noreply@example.com":{"provider":"Smtp","fromName":"No Reply","smtp":{"host":"smtp.example.com","port":587,"enableSsl":true,"username":"smtp-user","password":"smtp-password"}}}
```

### Amazon SES `.env` using the AWS default credential chain

Use this form when the runtime environment supplies AWS credentials through IAM role, environment variables, shared credentials, or another AWS SDK-supported credential source.

```env
MAIL_SENDER_CONFIG_JSON={"alerts@example.com":{"provider":"AmazonSes","fromName":"Alerts","amazonSes":{"region":"us-east-1"}}}
```

### Azure Email Communication Service `.env`

```env
MAIL_SENDER_CONFIG_JSON={"notifications@example.com":{"provider":"AzureEmailCommunicationService","azureEmailCommunicationService":{"connectionString":"endpoint=https://example.communication.azure.com/;accesskey=replace_with_access_key"}}}
```

### OpenTelemetry collector (OTLP)

```env
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317
MAIL_SENDER_CONFIG_JSON={"smtp@example.com":{"provider":"Smtp","smtp":{"host":"smtp.example.com","port":587,"enableSsl":true}}}
```

## Operation

### Health checks

| Endpoint | Meaning |
|---|---|
| `/health/live` | The process answers. |
| `/health/ready` | Messages can be stored. The body is `Degraded` when a message has been waiting for more than 15 minutes. |

Both also work over plain HTTP and need no key.

### Metrics

| Metric | Description |
|---|---|
| `mail.delivery.attempt.duration` | Duration and number of attempts by `provider` and `outcome`. |
| `mail.outbox.pending` | Deliveries waiting to be sent. |
| `mail.requests.rejected` | Rejected requests by `code`. |

Useful alerts: a growing `mail.outbox.pending`, and any outcome of `provider_configuration` or `outcome_unknown`.

### Logs

Files are written to `logs/mailservice-<date>.log`, kept for 7 days and limited to 100 MB each. Every line contains the trace id of the request and the id of the message. Message contents, recipients and API keys are not logged by the service, but a provider's error text can contain a recipient address.

Change the log level without a new build in the `Serilog:MinimumLevel` section of `appsettings.json`. Startup failures are also written to the Windows Event Log under **Application**, source **.NET Runtime**.

### Security limitations

The SMTP provider currently accepts any TLS certificate, and `enableSsl: true` falls back to an unencrypted connection when the server does not offer TLS. Use it only with servers on a trusted network until this is changed. See F-01 and F-02 in [findings.md](findings.md).

## Development

```powershell
dotnet run --project MailService.Api      # https://localhost:7012 and http://localhost:5127
dotnet test --solution MailService.slnx
```

The tests run the whole service against local fake SMTP and HTTP servers and need no accounts or network access.

`MailService.Api` contains:

| Folder | Content |
|---|---|
| `Endpoints` | HTTP contract: authentication, validation, limits and responses. |
| `Outbox` | Durable queue, worker, retry decisions and metrics. |
| `Services` | One `IEmailProvider` per provider. A provider makes a single attempt and reports how it failed. |
| `Configuration`, `Infrastructure` | Settings, key file, logging, telemetry and startup. |

To publish a release, push a tag such as `v1.2.0`. The workflow tests the code, builds the deployment package and the installer with that version, and creates the GitHub release.

## Host on IIS (Windows)

To update an existing deployment, use the [deployment package](deploy/README.md). For a new server, use the [installer](installer/README.md), or follow these steps:

### 1. Install IIS and the .NET Hosting Bundle

1. Turn on **Internet Information Services** and the features you need (at minimum **Web Management Tools** and **World Wide Web Services**). On Windows Server this is done in **Server Manager → Add Roles and Features**; on Windows client editions, **Turn Windows features on or off**.
2. Install the **[ASP.NET Core Hosting Bundle](https://learn.microsoft.com/aspnet/core/host-and-deploy/iis/hosting-bundle)** for the **same major .NET version** as the app. This repository targets **`net10.0`** (`MailService.Api.csproj`), so install the bundle that includes that runtime. The hosting bundle installs the .NET runtime and the IIS **AspNetCoreModuleV2** shim.

Restart IIS after installing the bundle (for example `iisreset` from an elevated command prompt, or restart the server).

### 2. Publish the application

On a machine with the SDK, from the repository root:

```powershell
dotnet publish .\MailService.Api\MailService.Api.csproj -c Release -o C:\Publish\MailService.Api
```

Use any output folder you prefer; that folder becomes the IIS site’s **physical path**.

The publish output includes `web.config`, which tells IIS to forward requests to your app via ANCM.

### 3. Prepare the data directory

Create a folder such as `C:\ProgramData\Taskscape\MailService`, copy your `.env` file into it, and give access only to administrators, `SYSTEM` and the application pool identity (**Modify**). Then create `appsettings.Production.json` next to `MailService.Api.dll`:

```json
{
  "MailService": {
    "DataDirectory": "C:\\ProgramData\\Taskscape\\MailService"
  }
}
```

### 4. Create the app pool and site in IIS Manager

1. Open **IIS Manager** > **Application Pools** > **Add Application Pool** and choose **.NET CLR version: No Managed Code**. The app runs inside the IIS worker process and brings its own runtime.
2. In the pool's **Advanced Settings**, set **Start Mode** to `AlwaysRunning` and **Idle Time-out** to `0`. **Otherwise IIS stops the app when no requests arrive, and queued mail waits until the next request.**
3. Under **Sites** > **Add Website**, choose your publish folder as the physical path and an **https** binding with a certificate.
4. Add the [API key](#api-key) to the pool's environment variables.
5. In the site's **Advanced Settings**, set **Preload Enabled** to `True`. This needs the IIS feature **Application Initialization**.

If the app is installed under an application such as `/MailService`, prefix the path: `POST https://your-server/MailService/api/mail/send`.

### 5. HTTPS and firewall

- For **HTTPS**, create a binding in IIS and assign a server certificate (internal CA, public CA, or development certificate).
- Open **Windows Defender Firewall** (or your network firewall) for the HTTP/HTTPS ports you expose.

### 6. If something fails

- **500.3x or the app does not start:** open **Event Viewer > Windows Logs > Application** and look for the sources **.NET Runtime** and **IIS AspNetCore Module V2**. Common reasons are a missing `MAIL_SENDER_API_KEY` or `.env`, missing permission on the data directory and a missing hosting bundle.
- **`403` with `https_required`:** the request arrived over plain HTTP. If a reverse proxy ends HTTPS, add its address to `TrustedProxies`.
- **`401`:** the log shows the address of the caller and whether the key was missing or wrong.
- **`202` instead of `200`:** the provider is slow or unavailable. The log and `GET /api/mail/messages/{id}` show the reason.

## Upgrading from the first version

Existing `.env` files and request bodies keep working. Go through the [checklist for client applications](samples/README.md#changing-a-client-written-for-the-first-version), and check these points on the server before you upgrade:

| Change | What to do |
|---|---|
| There is one API key, in the environment variable `MAIL_SENDER_API_KEY`. The key file of the first version is not read any more. | Set the variable before you upgrade. Give every application that key. Delete the old key file after the upgrade. |
| Plain HTTP is rejected. | Move clients to HTTPS, or set `MailService:RequireHttps` to `false`. |
| `202` and `207` are new success answers. | `202` means the message will still be sent; do not repeat it. Clients that send to several recipients should check `recipients`. |
| Error bodies are `application/problem+json`. | Only matters to clients that parse error texts. Failures that used to be `500` now have specific codes. |
| Every recipient gets a separate e-mail. | Recipients no longer see each other or reply to all. |
| `.env` is checked more strictly. | Unknown properties, invalid ports and invalid regions stop the startup. Run the new version once with your `.env` before you upgrade production. |
| Queued mail needs a running app. | Set the idle time-out to `0` as described for IIS. The deployment script and the installer do this. |
| `appsettings.json` and `web.config` are no longer overwritten by the installer. | Your changes stay. New settings use their defaults. |
