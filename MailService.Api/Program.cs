using System.Net.Mail;
using Microsoft.AspNetCore.Diagnostics;
using MailService.Api.Configuration;
using MailService.Api.Contracts;
using MailService.Api.Infrastructure;
using MailService.Api.Services;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

Log.Logger = LocalFileLogging.CreateLogger(builder.Environment);
builder.Services.AddSerilog(Log.Logger, dispose: true);

try
{
    builder.Services.AddOpenApi();
    builder.Services.AddSingleton<EmailSenderService>();

    var envFilePath = Path.Combine(builder.Environment.ContentRootPath, ".env");
    var apiKeysFilePath = Path.Combine(builder.Environment.ContentRootPath, "api-keys.json");
    SecretConfiguration secretConfiguration;
    ApiKeyConfiguration apiKeyConfiguration;

    // Reason: API keys are machine-local credentials, so they are loaded from a separate file that is generated only when missing.
    apiKeyConfiguration = ApiKeyConfigurationFile.LoadOrCreate(apiKeysFilePath);
    secretConfiguration = EnvFileReader.Load(envFilePath);
    Log.Information("Loaded {ApiKeyCount} API keys from {ApiKeysFilePath}.", apiKeyConfiguration.ValidApiKeys.Count, apiKeysFilePath);
    Log.Information("Loaded {SenderCount} sender configurations from {EnvFilePath}.", secretConfiguration.SenderByEmail.Count, envFilePath);
    Log.Information("Remote telemetry destination: {TelemetryDestination}.", DescribeTelemetryDestination(secretConfiguration.Telemetry));

    builder.Services.AddSingleton(secretConfiguration);
    builder.Services.AddSingleton(apiKeyConfiguration);
    builder.Services.AddConfiguredTelemetry(builder.Environment, secretConfiguration.Telemetry);

    var app = builder.Build();

    app.UseExceptionHandler(exceptionHandlerApp =>
    {
        exceptionHandlerApp.Run(async context =>
        {
            var exceptionFeature = context.Features.Get<IExceptionHandlerPathFeature>();
            var exceptionLogger = context.RequestServices
                .GetRequiredService<ILoggerFactory>()
                .CreateLogger("UnhandledRequestException");

            // Reason: any exception outside endpoint-specific handling must still be logged with the request path before returning 500.
            exceptionLogger.LogError(
                exceptionFeature?.Error,
                "Unhandled exception while processing {Path}.",
                exceptionFeature?.Path ?? context.Request.Path.Value);

            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsJsonAsync(new
            {
                Message = "Unhandled server error."
            });
        });
    });

    app.UseSerilogRequestLogging();

    if (app.Environment.IsDevelopment())
    {
        app.MapOpenApi();
    }

    app.UseHttpsRedirection();

    app.MapPost("/api/mail/send", async (
        SendEmailRequest request,
        ApiKeyConfiguration apiKeys,
        SecretConfiguration secrets,
        EmailSenderService emailSender,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken) =>
    {
        var logger = loggerFactory.CreateLogger("SendMailEndpoint");

        if (!apiKeys.Contains(request.ApiKey))
        {
            // Reason: missing, blank, and unknown API keys must all fail as access denied before any sender or recipient data is processed.
            logger.LogWarning("Rejected mail request due to invalid API key.");
            return Results.Json(new { Message = "Access denied." }, statusCode: StatusCodes.Status401Unauthorized);
        }

        if (string.IsNullOrWhiteSpace(request.FromEmail))
        {
            // Reason: provider routing is keyed by sender address, so requests without a sender cannot be delivered deterministically.
            return Results.BadRequest("Field 'fromEmail' is required.");
        }

        var senderEmail = request.FromEmail.Trim();
        if (!secrets.SenderByEmail.TryGetValue(senderEmail, out var senderConfiguration))
        {
            // Reason: only configured sender addresses are allowed to prevent clients from spoofing arbitrary From addresses.
            return Results.BadRequest("No sender configuration found for the supplied fromEmail.");
        }

        if (request.ToEmails is null || request.ToEmails.Count == 0 || request.ToEmails.Any(string.IsNullOrWhiteSpace))
        {
            return Results.BadRequest("Field 'toEmails' must contain at least one valid e-mail.");
        }

        // Reason: trim recipient addresses once after validation so all provider implementations receive the same normalized list.
        var toEmails = request.ToEmails.Select(toEmail => toEmail.Trim()).ToArray();
        if (toEmails.Any(toEmail => !IsValidEmailAddress(toEmail)))
        {
            return Results.BadRequest("Field 'toEmails' contains an invalid e-mail address.");
        }

        if (string.IsNullOrWhiteSpace(request.Subject))
        {
            return Results.BadRequest("Field 'subject' is required.");
        }

        if (string.IsNullOrWhiteSpace(request.MessageType))
        {
            // Reason: callers must choose the exact body format so the endpoint can validate the matching payload before delivery.
            return Results.BadRequest("Field 'messageType' is required. Supported values: PlainText, Html, Both.");
        }

        var messageType = request.MessageType.Trim();
        if (!EmailMessageTypes.IsKnown(messageType))
        {
            return Results.BadRequest("Field 'messageType' must be one of: PlainText, Html, Both.");
        }

        if (EmailMessageTypes.RequiresPlainText(messageType) && string.IsNullOrWhiteSpace(request.PlainTextBody))
        {
            return Results.BadRequest("Field 'plainTextBody' is required when 'messageType' is PlainText or Both.");
        }

        if (EmailMessageTypes.RequiresHtml(messageType) && string.IsNullOrWhiteSpace(request.HtmlBody))
        {
            return Results.BadRequest("Field 'htmlBody' is required when 'messageType' is Html or Both.");
        }

        // Reason: unrequested body parts are cleared so providers deliver exactly the format selected by messageType.
        var plainTextBody = EmailMessageTypes.RequiresPlainText(messageType) ? request.PlainTextBody : null;
        var htmlBody = EmailMessageTypes.RequiresHtml(messageType) ? request.HtmlBody : null;

        try
        {
            await emailSender.SendAsync(
                senderEmail,
                senderConfiguration,
                toEmails,
                request.Subject,
                plainTextBody,
                htmlBody,
                cancellationToken);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Mail send request was cancelled for sender {Sender}.", senderEmail);
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Mail send failed for sender {Sender}.", senderEmail);
            return Results.Problem("Mail sending failed. Check server logs for details.", statusCode: 500);
        }

        return Results.Ok(new
        {
            Message = "Mail sent successfully."
        });
    });

    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "MailService.Api terminated unexpectedly.");
    throw;
}
finally
{
    Log.CloseAndFlush();
}

/// <summary>
/// Describes which remote telemetry destination will be used after startup configuration is loaded.
/// </summary>
/// <param name="telemetryConfiguration">Loaded telemetry configuration.</param>
/// <returns>Human-readable telemetry destination summary.</returns>
static string DescribeTelemetryDestination(TelemetryConfiguration telemetryConfiguration)
{
    if (telemetryConfiguration.HasApplicationInsights && telemetryConfiguration.HasZipkin)
    {
        // Reason: Application Insights has precedence, so startup logs should make ignored Zipkin configuration visible.
        return "Application Insights (Zipkin configured but ignored)";
    }

    if (telemetryConfiguration.HasApplicationInsights)
    {
        return "Application Insights";
    }

    return telemetryConfiguration.HasZipkin ? "Zipkin" : "None";
}

/// <summary>
/// Performs basic recipient e-mail address validation before provider SDKs receive the request.
/// </summary>
/// <param name="emailAddress">Recipient e-mail address from the request.</param>
/// <returns>True when the address can be parsed without rewriting it.</returns>
static bool IsValidEmailAddress(string emailAddress)
{
    try
    {
        var parsedAddress = new MailAddress(emailAddress);
        return string.Equals(parsedAddress.Address, emailAddress, StringComparison.OrdinalIgnoreCase);
    }
    catch (FormatException)
    {
        return false;
    }
}
