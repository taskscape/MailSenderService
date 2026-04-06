using MailService.Api.Configuration;
using MailService.Api.Contracts;
using MailService.Api.Infrastructure;
using MailService.Api.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddSingleton<EmailSenderService>();

var envFilePath = Path.Combine(builder.Environment.ContentRootPath, ".env");
SecretConfiguration secretConfiguration;
try
{
    secretConfiguration = EnvFileReader.Load(envFilePath);
}
catch (Exception ex)
{
    throw new InvalidOperationException(
        "Unable to start MailService.Api because .env configuration is invalid. " +
        $"Expected file at '{envFilePath}'.",
        ex);
}

builder.Services.AddSingleton(secretConfiguration);

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

app.MapPost("/api/mail/send", async (
    SendEmailRequest request,
    SecretConfiguration secrets,
    EmailSenderService emailSender,
    ILoggerFactory loggerFactory) =>
{
    var logger = loggerFactory.CreateLogger("SendMailEndpoint");

    if (!string.Equals(request.ApiKey, secrets.ApiKey, StringComparison.Ordinal))
    {
        logger.LogWarning("Rejected mail request due to invalid API key.");
        return Results.Unauthorized();
    }

    if (string.IsNullOrWhiteSpace(request.FromEmail))
    {
        return Results.BadRequest("Field 'fromEmail' is required.");
    }

    if (!secrets.SmtpByFromEmail.TryGetValue(request.FromEmail, out var smtpConfiguration))
    {
        return Results.BadRequest("No SMTP configuration found for the supplied fromEmail.");
    }

    if (request.ToEmails.Count == 0 || request.ToEmails.Any(string.IsNullOrWhiteSpace))
    {
        return Results.BadRequest("Field 'toEmails' must contain at least one valid e-mail.");
    }

    if (string.IsNullOrWhiteSpace(request.Subject))
    {
        return Results.BadRequest("Field 'subject' is required.");
    }

    if (string.IsNullOrWhiteSpace(request.PlainTextBody) && string.IsNullOrWhiteSpace(request.HtmlBody))
    {
        return Results.BadRequest("Either 'plainTextBody' or 'htmlBody' must be provided.");
    }

    try
    {
        await emailSender.SendAsync(
            smtpConfiguration,
            request.ToEmails,
            request.Subject,
            request.PlainTextBody,
            request.HtmlBody);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Mail send failed for sender {Sender}.", request.FromEmail);
        return Results.Problem("Mail sending failed. Check server logs for details.", statusCode: 500);
    }

    return Results.Ok(new
    {
        Message = "Mail sent successfully."
    });
});

app.Run();
