# MailSenderService samples

The same small client in [C#](csharp/README.md), [PHP](php/README.md) and [Python](python/README.md). For websites, there is also a [contact form handler in PHP](php/README.md#contact-form). They need the version of the service with the outbox: they send the API key in a header, which the first version rejects with `401`.

## What a client should do

1. **Send the API key in the `X-Api-Key` header**, over HTTPS.
2. **Send an `Idempotency-Key`** that identifies the message, and repeat the request with the *same* key when no answer arrives. The service then never sends the message twice. Store the key with your data or derive it, for example `webshop-order-4711-confirmation`. Start it with the name of your application, because all applications share these keys.
3. **Use a timeout of more than 25 seconds.** That is how long the service waits before it answers `202`.
4. **Repeat only when it makes sense:** when there was no answer, or when the answer has a `Retry-After` header.
5. **Handle these answers:**

| Status | What to do |
|---|---|
| `200` | Done. |
| `202` | Treat as success. The service keeps trying for up to 24 hours. **Do not send it again.** Ask `GET /api/mail/messages/{id}` if you need the final result. |
| `207` | Some recipients did not get the email. Look at `recipients`, and send a new message only to those with the status `Failed` after correcting the address. |
| `429`, `503` | Not accepted. Repeat after `Retry-After`. |
| `504` | The email may have been sent. Repeat it with a new key only if a duplicate is acceptable. |
| Other `4xx`, `502` | Repeating does not help. Log `code` and `traceId`. |

## Changing a client written for the first version

Existing clients keep working without changes, if they use the service's one API key and HTTPS, and treat every `2xx` status as success. Check each client for these points:

| If the client... | Then... |
|---|---|
| has a different API key than the others | The service now accepts a single key. Set that key in every client. |
| calls the service over `http://` | It gets `403`. Change the address to HTTPS **before** the service is upgraded, or allow HTTP temporarily with `MailService:RequireHttps`. |
| accepts only `200` as success, for example `if ($httpCode !== 200)` | It treats `202` as an error. If it then repeats the request without an `Idempotency-Key`, **recipients get duplicates**. Accept `202` too. |
| has a timeout of 25 seconds or less | It gives up while the service is still waiting, with the same risk. Use 60 seconds. |
| sends to several recipients | They now get separate emails. Check `recipients` when the status is `207`. |
| shares the limit of 600 recipients per minute with other applications, or sends to more than 50 per request | It gets `400` or `429`. Split the requests, or raise the limits in the service settings. |
| reads the text of error responses | Errors are now `application/problem+json`. Use `code`. |
| sends `apiKey` in the body | Still works. Move the key to the header when convenient; the service log shows the addresses of applications that have not done so yet. |
