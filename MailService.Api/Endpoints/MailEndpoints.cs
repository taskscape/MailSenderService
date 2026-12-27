using System.Text.Json;
using MailService.Api.Configuration;
using MailService.Api.Contracts;
using MailService.Api.Outbox;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace MailService.Api.Endpoints;

public static class MailEndpoints
{
    private const string IdempotencyKeyHeader = "Idempotency-Key";
    private const string RespondAsyncPreference = "respond-async";

    private static readonly TimeSpan MinPollDelay = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan MaxPollDelay = TimeSpan.FromMilliseconds(500);

    public static void MapMailEndpoints(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<IOptions<MailServiceOptions>>().Value;

        app.MapPost("/api/mail/send", SendAsync)
            .WithName("SendMail")
            .WithSummary("Stores an e-mail and waits for the result, or returns immediately with 'Prefer: respond-async'.")
            .Accepts<SendEmailRequest>("application/json")
            .Produces<MessageResponse>()
            .Produces<MessageResponse>(StatusCodes.Status202Accepted)
            .Produces<MessageResponse>(StatusCodes.Status207MultiStatus)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout)
            .WithMetadata(new RequestSizeLimitAttribute(options.MaxRequestBodyBytes));

        app.MapGet("/api/mail/messages/{id:guid}", GetStatus)
            .WithName("GetMessage")
            .WithSummary("Returns the delivery status of a message.")
            .Produces<MessageResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> SendAsync(
        HttpContext httpContext,
        ApiKeyAuthenticator authenticator,
        SendEmailRequestValidator validator,
        RequestLimiter limiter,
        OutboxStore store,
        OutboxWorker worker,
        MailTelemetry telemetry,
        IOptions<MailServiceOptions> options,
        ILogger<OutboxStore> logger)
    {
        var remoteAddress = ApiKeyAuthenticator.GetRemoteAddress(httpContext);

        // A key in the header is checked before the body is read, so unknown callers cannot make the service parse large bodies.
        var headerKey = ApiKeyAuthenticator.ReadHeaderKey(httpContext.Request);
        var checkBeforeBody = headerKey is not null || !options.Value.AllowApiKeyInBody;
        if (checkBeforeBody && authenticator.Authenticate(httpContext, headerKey) is { } headerProblem)
        {
            return headerProblem;
        }

        SendEmailRequest? request;
        try
        {
            if (!httpContext.Request.HasJsonContentType())
            {
                return Reject(StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type", "The Content-Type must be application/json.");
            }

            request = await httpContext.Request.ReadFromJsonAsync<SendEmailRequest>(httpContext.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            return Reject(StatusCodes.Status400BadRequest, "malformed_json", $"The request body is not valid JSON at '{ex.Path ?? "$"}'.");
        }

        if (request is null)
        {
            return Reject(StatusCodes.Status400BadRequest, "malformed_json", "The request body must be a JSON object.");
        }

        if (!checkBeforeBody && authenticator.Authenticate(httpContext, request.ApiKey, fromBody: true) is { } bodyProblem)
        {
            return bodyProblem;
        }

        var idempotencyKey = httpContext.Request.Headers.TryGetValue(IdempotencyKeyHeader, out var keyValue) ? keyValue.ToString() : null;
        var respondAsync = httpContext.Request.Headers.GetCommaSeparatedValues("Prefer")
            .Any(preference => string.Equals(preference.Trim(), RespondAsyncPreference, StringComparison.OrdinalIgnoreCase));

        var (message, validationProblem) = validator.Validate(request, idempotencyKey, respondAsync);
        if (message is null)
        {
            return Reject(validationProblem!.StatusCode, validationProblem.Code, validationProblem.Detail);
        }

        if (limiter.TryAcquireRecipients(message.ToEmails.Count) is { } retryAfter)
        {
            return Reject(StatusCodes.Status429TooManyRequests, "rate_limited", "The service has reached its recipients-per-minute limit.", retryAfter);
        }

        EnqueueResult enqueued;
        try
        {
            enqueued = store.Enqueue(message);
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            logger.LogError(ex, "A message from {RemoteAddress} could not be stored and was not accepted.", remoteAddress);
            return Reject(
                StatusCodes.Status503ServiceUnavailable, "storage_unavailable", "The message could not be stored and was not accepted.", TimeSpan.FromSeconds(30));
        }

        switch (enqueued.Outcome)
        {
            case EnqueueOutcome.KeyReused:
                return Reject(
                    StatusCodes.Status409Conflict, "idempotency_key_reused", "This Idempotency-Key was already used for a different message.");

            case EnqueueOutcome.QueueFull:
                logger.LogError("The outbox is full. A message from {RemoteAddress} was not accepted.", remoteAddress);
                return Reject(
                    StatusCodes.Status503ServiceUnavailable, "queue_full", "Too many messages are waiting; this one was not accepted.", TimeSpan.FromMinutes(1));

            case EnqueueOutcome.Replayed:
                httpContext.Response.Headers["Idempotency-Replayed"] = "true";
                break;

            default:
                worker.Wake();
                break;
        }

        using var scope = logger.BeginScope(new Dictionary<string, object> { ["MessageId"] = enqueued.MessageId });
        logger.LogInformation(
            "{Outcome} message from {RemoteAddress} using {From} for {RecipientCount} recipients.",
            enqueued.Outcome == EnqueueOutcome.Replayed ? "Recognised repeated" : "Accepted",
            remoteAddress,
            message.FromEmail,
            message.ToEmails.Count);

        if (respondAsync)
        {
            httpContext.Response.Headers["Preference-Applied"] = RespondAsyncPreference;
        }

        try
        {
            var wait = respondAsync ? TimeSpan.Zero : TimeSpan.FromSeconds(options.Value.SynchronousWaitSeconds);
            var state = await WaitForResultAsync(store, enqueued.MessageId, wait, httpContext.RequestAborted).ConfigureAwait(false);
            return CreateResponse(httpContext, state);
        }
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            logger.LogInformation("The caller disconnected before the result was known. Delivery continues.");
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }

        IResult Reject(int statusCode, string code, string detail, TimeSpan? retryAfter = null)
        {
            telemetry.RecordRejectedRequest(code);
            logger.LogWarning("Rejected mail request from {RemoteAddress} with {StatusCode}: {Code}.", remoteAddress, statusCode, code);
            return ApiProblem.Create(statusCode, code, detail, retryAfter);
        }
    }

    private static IResult GetStatus(Guid id, HttpContext httpContext, ApiKeyAuthenticator authenticator, OutboxStore store)
    {
        var problem = authenticator.Authenticate(httpContext, ApiKeyAuthenticator.ReadHeaderKey(httpContext.Request));
        if (problem is not null)
        {
            return problem;
        }

        return store.GetMessage(id) is { } state
            ? Results.Ok(MessageResponse.From(state))
            : ApiProblem.Create(StatusCodes.Status404NotFound, "message_not_found", "No such message, or its result is no longer kept.");
    }

    /// <summary>
    /// Waits until every recipient has a final result or the time is up. Disconnecting only ends the wait, never the delivery.
    /// </summary>
    private static async Task<MessageState> WaitForResultAsync(
        OutboxStore store,
        Guid messageId,
        TimeSpan maxWait,
        CancellationToken cancellationToken)
    {
        var startedAt = TimeProvider.System.GetTimestamp();
        var delay = MinPollDelay;
        while (true)
        {
            // Reading the database also covers a message that another process sends during an IIS recycle.
            var state = store.GetMessage(messageId)
                ?? throw new InvalidOperationException($"Message {messageId} disappeared from the outbox.");
            if (state.IsFinal || TimeProvider.System.GetElapsedTime(startedAt) >= maxWait)
            {
                return state;
            }

            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            delay = delay * 1.5 < MaxPollDelay ? delay * 1.5 : MaxPollDelay;
        }
    }

    internal static IResult CreateResponse(HttpContext httpContext, MessageState state)
    {
        var response = MessageResponse.From(state);
        var statusUrl = $"{httpContext.Request.PathBase}/api/mail/messages/{state.MessageId}";
        if (!state.IsFinal)
        {
            return Results.Accepted(statusUrl, response);
        }

        var statuses = state.Deliveries.Select(delivery => delivery.Status).ToArray();
        if (statuses.All(status => status == DeliveryStatus.Sent))
        {
            return Results.Ok(response);
        }

        if (statuses.Contains(DeliveryStatus.Sent))
        {
            // An error status would invite the caller to repeat the request, including for those who already received it.
            return Results.Json(response, statusCode: StatusCodes.Status207MultiStatus);
        }

        var codes = state.Deliveries.Select(delivery => delivery.ErrorCode).ToHashSet();
        var (statusCode, code, detail) =
            statuses.Contains(DeliveryStatus.Unknown)
                ? (StatusCodes.Status504GatewayTimeout, "outcome_unknown", "The provider did not confirm the message. It may have been sent; repeating it can create a duplicate.")
            : statuses.Contains(DeliveryStatus.Expired)
                ? (StatusCodes.Status503ServiceUnavailable, "expired", "The provider stayed unavailable for the whole retry period.")
            : codes.Contains("provider_configuration")
                ? (StatusCodes.Status502BadGateway, "provider_configuration", "The provider refused the service's settings. The operator has to correct them.")
            : codes.Contains("internal_error")
                ? (StatusCodes.Status500InternalServerError, "internal_error", "Mail sending failed. Check server logs for details.")
                : (StatusCodes.Status422UnprocessableEntity, "rejected", "The provider rejected the recipient or the message.");

        return ApiProblem.Create(statusCode, code, detail, extensions: new Dictionary<string, object?>
        {
            ["id"] = state.MessageId,
            ["recipients"] = response.Recipients
        });
    }
}
