using System.Net;
using System.Text.RegularExpressions;
using MailService.Api.Tests.Support;

namespace MailService.Api.Tests;

public sealed partial class DeliveryTests
{
    [Fact]
    public async Task Every_recipient_gets_a_separate_message()
    {
        await using var smtp = new FakeSmtpServer();
        await using var app = MailServiceApp.WithSmtp(smtp.Port);

        var response = await app.CreateClient().SendMailAsync(["a@example.com", "b@example.com", "A@example.com"]);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var message = await response.ReadMessageAsync();
        Assert.Equal("Sent", message.Status);
        Assert.All(message.Recipients, recipient => Assert.Contains("queued as FAKE", recipient.ProviderReference, StringComparison.Ordinal));
        Assert.Equal(["To: a@example.com", "To: b@example.com"], smtp.Messages.Select(text => ToHeader().Match(text).Value).Order());
        Assert.All(smtp.Messages, text => Assert.Matches(@"Message-Id: <[0-9a-f]{32}@sender\.test>", text));
    }

    [Fact]
    public async Task Lost_connection_after_transmission_is_unknown_and_never_repeated()
    {
        await using var smtp = new FakeSmtpServer();
        smtp.Next(SmtpBehavior.DropAfterMessage);
        await using var app = MailServiceApp.WithSmtp(smtp.Port);

        var response = await app.CreateClient().SendMailAsync();

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Equal("outcome_unknown", await response.ReadCodeAsync());
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Single(smtp.Messages);
        Assert.Equal(1, smtp.Connections);
    }

    [Fact]
    public async Task Failures_before_transmission_and_temporary_replies_are_retried_with_the_same_message_id()
    {
        await using var smtp = new FakeSmtpServer();
        smtp.Next(SmtpBehavior.DropBeforeMessage, SmtpBehavior.TemporaryError, SmtpBehavior.Accept);
        await using var app = MailServiceApp.WithSmtp(smtp.Port);

        var response = await app.CreateClient().SendMailAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, Assert.Single((await response.ReadMessageAsync()).Recipients).Attempts);
        Assert.Single(smtp.Messages);
        var log = app.ReadLog();
        Assert.Contains("Attempt 1 of delivery", log, StringComparison.Ordinal);
        Assert.Contains("Attempt 2 of delivery", log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rejected_recipient_does_not_affect_the_others()
    {
        await using var smtp = new FakeSmtpServer();
        await using var app = MailServiceApp.WithSmtp(smtp.Port);
        var client = app.CreateClient();

        var mixed = await client.SendMailAsync(["good@example.com", "unknown@example.com"]);
        Assert.Equal(HttpStatusCode.MultiStatus, mixed.StatusCode);
        var message = await mixed.ReadMessageAsync();
        Assert.Equal("PartiallySent", message.Status);
        Assert.Equal(["Sent", "Failed"], message.Recipients.Select(recipient => recipient.Status));
        Assert.Contains("No such user", message.Recipients[1].Detail, StringComparison.Ordinal);

        var rejected = await client.SendMailAsync(["unknown@example.com"]);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Equal("rejected", await rejected.ReadCodeAsync());
    }

    [Fact]
    public async Task Rejected_login_fails_at_once_for_a_waiting_caller_and_is_retried_for_a_background_message()
    {
        await using var smtp = new FakeSmtpServer { Behavior = SmtpBehavior.RejectLogin };
        await using var app = MailServiceApp.WithSmtp(smtp.Port);
        var client = app.CreateClient();

        var waiting = await client.SendMailAsync();
        Assert.Equal(HttpStatusCode.BadGateway, waiting.StatusCode);
        Assert.Equal("provider_configuration", await waiting.ReadCodeAsync());
        Assert.DoesNotContain("Bad credentials", await waiting.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);

        var background = await (await client.SendMailAsync(respondAsync: true)).ReadMessageAsync();
        await client.WaitForStatusAsync(background.Id, message => message.Recipients[0].Code == "provider_configuration" && message.Status == "Pending");
        smtp.Behavior = SmtpBehavior.Accept;
        await client.WaitForStatusAsync(background.Id, message => message.Status == "Sent");
    }

    [Fact]
    public async Task Hung_server_does_not_block_the_caller()
    {
        await using var smtp = new FakeSmtpServer { Behavior = SmtpBehavior.Hang };
        await using var app = MailServiceApp.WithSmtp(smtp.Port).With("SynchronousWaitSeconds", "1");
        var client = app.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(5);

        var response = await client.SendMailAsync();

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var id = (await response.ReadMessageAsync()).Id;
        Assert.Equal($"/api/mail/messages/{id}", response.Headers.Location?.ToString());

        await client.WaitForStatusAsync(id, message => message.Recipients[0].Code == "provider_unavailable");
        smtp.Behavior = SmtpBehavior.Accept;
        await client.WaitForStatusAsync(id, message => message.Status == "Sent");
    }

    [Fact]
    public async Task Disconnected_caller_does_not_stop_the_delivery()
    {
        await using var smtp = new FakeSmtpServer();
        smtp.Next(SmtpBehavior.ConfirmSlowly);
        await using var app = MailServiceApp.WithSmtp(smtp.Port);
        var client = app.CreateClient();
        client.Timeout = TimeSpan.FromMilliseconds(500);

        await Assert.ThrowsAsync<TaskCanceledException>(() => client.SendMailAsync(idempotencyKey: "disconnect"));

        var repeated = await app.CreateClient().SendMailAsync(idempotencyKey: "disconnect");
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.Single(smtp.Messages);
    }

    [Fact]
    public async Task Repeated_idempotency_key_returns_the_first_result()
    {
        await using var smtp = new FakeSmtpServer();
        await using var app = MailServiceApp.WithSmtp(smtp.Port);
        var client = app.CreateClient();

        var first = await (await client.SendMailAsync(idempotencyKey: "order-1")).ReadMessageAsync();
        var second = await client.SendMailAsync(idempotencyKey: "order-1");
        var changed = await client.SendMailAsync(idempotencyKey: "order-1", subject: "Different");

        Assert.Equal(first.Id, (await second.ReadMessageAsync()).Id);
        Assert.Equal("true", second.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Equal("idempotency_key_reused", await changed.ReadCodeAsync());
        Assert.Single(smtp.Messages);
    }

    [Fact]
    public async Task Concurrent_requests_with_one_idempotency_key_send_one_message()
    {
        await using var smtp = new FakeSmtpServer();
        await using var app = MailServiceApp.WithSmtp(smtp.Port);
        var client = app.CreateClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => client.SendMailAsync(idempotencyKey: "same")));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Single(smtp.Messages);
    }

    [Fact]
    public async Task Accepted_message_survives_a_restart()
    {
        var directory = MailServiceApp.CreateTemporaryDirectory();
        int port;
        await using (var reserved = new FakeSmtpServer())
        {
            port = reserved.Port;
        }

        Guid id;
        await using (var app = MailServiceApp.WithSmtp(port, directory))
        {
            var response = await app.CreateClient().SendMailAsync(respondAsync: true);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            id = (await response.ReadMessageAsync()).Id;
        }

        await using (var smtp = new FakeSmtpServer(port))
        await using (var app = MailServiceApp.WithSmtp(port, directory))
        {
            await app.CreateClient().WaitForStatusAsync(id, message => message.Status == "Sent", seconds: 30);
            Assert.Single(smtp.Messages);
        }

        await MailServiceApp.DeleteDirectoryAsync(directory);
    }

    [Fact]
    public async Task Load_is_delivered_exactly_once()
    {
        await using var smtp = new FakeSmtpServer();
        await using var app = MailServiceApp.WithSmtp(smtp.Port).With("SynchronousWaitSeconds", "60");
        var client = app.CreateClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 100).Select(number => client.SendMailAsync(subject: $"Message {number}")));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Equal(100, smtp.Messages.Select(text => SubjectHeader().Match(text).Value).Distinct().Count());
        Assert.Equal(100, smtp.Messages.Count);
    }

    [GeneratedRegex("^To: \\S+", RegexOptions.Multiline)]
    private static partial Regex ToHeader();

    [GeneratedRegex("^Subject: Message \\d+", RegexOptions.Multiline)]
    private static partial Regex SubjectHeader();
}
