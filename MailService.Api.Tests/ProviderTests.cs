using System.Net;
using System.Text.Json;
using MailService.Api.Configuration;
using MailService.Api.Services;
using MailService.Api.Tests.Support;
using Microsoft.AspNetCore.Http;

namespace MailService.Api.Tests;

public sealed class ProviderTests
{
    [Fact]
    public async Task Azure_message_is_submitted_once_when_status_checks_fail()
    {
        await using var azure = await FakeHttpServer.StartAsync((context, server) =>
        {
            if (context.Request.Method == "GET")
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return Task.CompletedTask;
            }

            return AcceptAzureMessageAsync(context, server);
        });
        await using var app = MailServiceApp.WithAzure(azure.Url).With("AttemptTimeoutSeconds", "20").With("SynchronousWaitSeconds", "20");

        var response = await app.CreateClient().SendMailAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(azure.Requests, request => request.Method == "POST");
        Assert.InRange(azure.Requests.Count(request => request.Method == "GET"), 1, 3);
    }

    [Fact]
    public async Task Azure_retry_waits_as_requested_and_repeats_the_operation_id()
    {
        await using var azure = await FakeHttpServer.StartAsync((context, server) =>
        {
            if (server.Requests.Count == 1)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.Headers.RetryAfter = "3";
                return Task.CompletedTask;
            }

            return context.Request.Method == "GET"
                ? context.Response.WriteAsJsonAsync(new { id = "x", status = "Succeeded" })
                : AcceptAzureMessageAsync(context, server);
        });
        await using var app = MailServiceApp.WithAzure(azure.Url).With("AttemptTimeoutSeconds", "20").With("SynchronousWaitSeconds", "20");
        var startedAt = TimeProvider.System.GetTimestamp();

        var response = await app.CreateClient().SendMailAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(TimeProvider.System.GetElapsedTime(startedAt) > TimeSpan.FromSeconds(3));
        var submissions = azure.Requests.Where(request => request.Method == "POST").ToArray();
        Assert.Equal(2, submissions.Length);
        Assert.Single(submissions.Select(request => request.Headers["Operation-Id"].ToString()).Distinct());
    }

    [Fact]
    public async Task Azure_rejection_found_by_the_status_check_is_reported()
    {
        await using var azure = await FakeHttpServer.StartAsync((context, server) => context.Request.Method == "GET"
            ? context.Response.WriteAsJsonAsync(new { id = "x", status = "Failed", error = new { code = "EmailDropped", message = "suppressed" } })
            : AcceptAzureMessageAsync(context, server));
        await using var app = MailServiceApp.WithAzure(azure.Url).With("AttemptTimeoutSeconds", "20");

        var response = await app.CreateClient().SendMailAsync();

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("retires on 30 September 2028", app.ReadLog(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unreachable_provider_is_temporary_and_a_lost_answer_is_unknown()
    {
        await using var server = await FakeHttpServer.StartAsync((context, _) =>
        {
            context.Abort();
            return Task.CompletedTask;
        });
        using var client = ProviderHttp.CreateClient();

        var unreachable = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(new Uri("http://127.0.0.1:1/"), TestContext.Current.CancellationToken));
        var lost = await Assert.ThrowsAsync<HttpRequestException>(() => client.PostAsync(new Uri(server.Url), new StringContent("x"), TestContext.Current.CancellationToken));

        Assert.Equal(DeliveryFailureKind.Transient, ProviderHttp.ClassifyNoResponse(unreachable, "test").Kind);
        Assert.Equal(DeliveryFailureKind.OutcomeUnknown, ProviderHttp.ClassifyNoResponse(lost, "test").Kind);
    }

    [Theory]
    [InlineData(200, null, null)]
    [InlineData(400, "MessageRejected", DeliveryFailureKind.Rejected)]
    [InlineData(400, "MailFromDomainNotVerifiedException", DeliveryFailureKind.ProviderConfiguration)]
    [InlineData(403, "AccessDeniedException", DeliveryFailureKind.ProviderConfiguration)]
    [InlineData(429, "TooManyRequestsException", DeliveryFailureKind.Transient)]
    [InlineData(503, "ServiceUnavailable", DeliveryFailureKind.Transient)]
    public async Task Ses_is_called_once_per_attempt_and_answers_are_classified(int status, string? errorCode, DeliveryFailureKind? expected)
    {
        await using var ses = await FakeHttpServer.StartAsync((context, _) =>
        {
            context.Response.StatusCode = status;
            if (errorCode is not null)
            {
                context.Response.Headers["x-amzn-ErrorType"] = errorCode;
            }

            return context.Response.WriteAsync(errorCode is null ? """{"MessageId":"ses-1"}""" : """{"message":"problem"}""");
        });
        // Read by the AWS SDK when the client is created; no other test creates an SES client.
        Environment.SetEnvironmentVariable("AWS_ENDPOINT_URL", ses.Url);
        var sender = new SenderEmailConfiguration
        {
            Provider = EmailProviderKind.AmazonSes,
            FromName = "Alerts",
            AmazonSes = new AmazonSesConfiguration { Region = "eu-west-1", AccessKeyId = "id", SecretAccessKey = "secret" }
        };
        var email = new OutgoingEmail(Guid.NewGuid(), "alerts@sender.test", "to@example.com", "Subject", "Text", null, DateTimeOffset.UtcNow);
        var transmissions = 0;

        var send = new AmazonSesEmailProvider().SendAsync(email, sender, () => transmissions++, TestContext.Current.CancellationToken);

        if (expected is null)
        {
            Assert.Equal("ses-1", await send);
        }
        else
        {
            Assert.Equal(expected, (await Assert.ThrowsAsync<DeliveryException>(() => send)).Kind);
        }

        Assert.Equal(1, transmissions);
        using var body = JsonDocument.Parse(Assert.Single(ses.Requests).Body);
        Assert.Equal("Alerts <alerts@sender.test>", body.RootElement.GetProperty("FromEmailAddress").GetString());
    }

    [Theory]
    [InlineData("", "a@b.test")]
    [InlineData("Alerts", "Alerts <a@b.test>")]
    [InlineData("Sales, EU", "\"Sales, EU\" <a@b.test>")]
    [InlineData("Żółw", "=?utf-8?")]
    public void Ses_sender_name_is_encoded(string name, string expectedStart) =>
        Assert.StartsWith(expectedStart, AmazonSesEmailProvider.FormatSender(name, "a@b.test"), StringComparison.Ordinal);

    private static Task AcceptAzureMessageAsync(HttpContext context, FakeHttpServer server)
    {
        context.Response.StatusCode = StatusCodes.Status202Accepted;
        context.Response.Headers["Operation-Location"] = $"{server.Url}/emails/operations/x?api-version=2023-03-31";
        return context.Response.WriteAsJsonAsync(new { id = "x", status = "Running" });
    }
}
