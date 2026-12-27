using System.Net;
using System.Net.Http.Headers;
using System.Text;
using MailService.Api.Tests.Support;

namespace MailService.Api.Tests;

public sealed class ApiTests
{
    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task Malformed_json_is_a_client_error_in_every_environment(string environment)
    {
        await using var smtp = new FakeSmtpServer();
        await using var app = MailServiceApp.WithSmtp(smtp.Port, environment: environment);
        using var content = new StringContent("{bad", Encoding.UTF8, "application/json");

        var response = await app.CreateClient().PostAsync("/api/mail/send", content, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("malformed_json", await response.ReadCodeAsync());
    }

    [Fact]
    public async Task Keys_are_accepted_from_header_bearer_token_and_body()
    {
        await using var smtp = new FakeSmtpServer();
        await using var app = MailServiceApp.WithSmtp(smtp.Port);
        var bearer = app.CreateClient(apiKey: null);
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MailServiceApp.ApiKey);

        Assert.Equal(HttpStatusCode.OK, (await app.CreateClient().SendMailAsync()).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await bearer.SendMailAsync()).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.CreateClient(apiKey: null).SendMailAsync(bodyKey: MailServiceApp.ApiKey)).StatusCode);
        Assert.Contains("sends the API key in the request body", app.ReadLog(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Body_key_can_be_turned_off()
    {
        await using var smtp = new FakeSmtpServer();
        await using var app = MailServiceApp.WithSmtp(smtp.Port).With("AllowApiKeyInBody", "false");

        var response = await app.CreateClient(apiKey: null).SendMailAsync(bodyKey: MailServiceApp.ApiKey);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Failed_logins_are_limited_without_locking_out_valid_keys()
    {
        await using var smtp = new FakeSmtpServer();
        await using var app = MailServiceApp.WithSmtp(smtp.Port).With("MaxFailedLoginsPerAddressPerMinute", "2");
        var attacker = app.CreateClient("wrong-key");

        var first = await attacker.SendMailAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        Assert.Equal("access_denied", await first.ReadCodeAsync());
        await attacker.SendMailAsync();
        var limited = await attacker.SendMailAsync();

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        Assert.Equal(HttpStatusCode.OK, (await app.CreateClient().SendMailAsync()).StatusCode);
        var log = app.ReadLog();
        Assert.Contains("wrong API key", log, StringComparison.Ordinal);
        Assert.DoesNotContain("wrong-key", log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Recipients_are_limited_per_request_and_per_minute()
    {
        await using var smtp = new FakeSmtpServer();
        await using var app = MailServiceApp.WithSmtp(smtp.Port).With("MaxRecipients", "2").With("MaxRecipientsPerMinute", "3");
        var client = app.CreateClient();

        Assert.Equal("too_many_recipients", await (await client.SendMailAsync(["a@x.test", "b@x.test", "c@x.test"])).ReadCodeAsync());
        Assert.Equal(HttpStatusCode.OK, (await client.SendMailAsync(["a@x.test", "b@x.test"])).StatusCode);
        var limited = await client.SendMailAsync(["a@x.test", "b@x.test"]);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("rate_limited", await limited.ReadCodeAsync());
    }

    [Fact]
    public async Task Plain_http_is_rejected_except_for_health_checks()
    {
        await using var smtp = new FakeSmtpServer();
        await using var app = MailServiceApp.WithSmtp(smtp.Port);
        var client = app.CreateClient(scheme: "http");

        var response = await client.SendMailAsync();

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("https_required", await response.ReadCodeAsync());
        Assert.Empty(smtp.Messages);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Plain_http_can_be_allowed()
    {
        await using var smtp = new FakeSmtpServer();
        await using var app = MailServiceApp.WithSmtp(smtp.Port).With("RequireHttps", "false");

        Assert.Equal(HttpStatusCode.OK, (await app.CreateClient(scheme: "http").SendMailAsync()).StatusCode);
        Assert.Contains("RequireHttps is off", app.ReadLog(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Status_is_only_visible_with_the_key()
    {
        await using var smtp = new FakeSmtpServer();
        await using var app = MailServiceApp.WithSmtp(smtp.Port);
        var id = (await (await app.CreateClient().SendMailAsync()).ReadMessageAsync()).Id;

        Task<HttpResponseMessage> Get(string? key) =>
            app.CreateClient(key).GetAsync($"/api/mail/messages/{id}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, (await Get(MailServiceApp.ApiKey)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("wrong-key-0001")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(null)).StatusCode);
    }

    [Fact]
    public async Task Validation_failures_are_logged_with_address_and_reason()
    {
        await using var smtp = new FakeSmtpServer();
        await using var app = MailServiceApp.WithSmtp(smtp.Port);

        var response = await app.CreateClient().SendMailAsync(["not-an-address"]);

        Assert.Equal("invalid_to_email", await response.ReadCodeAsync());
        Assert.Contains("Rejected mail request from unknown with 400: invalid_to_email", app.ReadLog(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failed_delivery_is_logged_as_one_error_with_details()
    {
        await using var smtp = new FakeSmtpServer { Behavior = SmtpBehavior.RejectLogin };
        await using var app = MailServiceApp.WithSmtp(smtp.Port);

        await app.CreateClient().SendMailAsync();

        var log = app.ReadLog();
        Assert.Single(log.Split('\n'), line => line.StartsWith("MailService.Api.Services.DeliveryException", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Changed_senders_apply_without_a_restart()
    {
        await using var smtp = new FakeSmtpServer();
        await using var app = MailServiceApp.WithSmtp(1);
        var client = app.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live", TestContext.Current.CancellationToken)).StatusCode);

        app.WriteSenders(MailServiceApp.SmtpSenders(smtp.Port));
        await WaitForLogAsync(app, "Reloaded");
        Assert.Equal(HttpStatusCode.OK, (await client.SendMailAsync()).StatusCode);

        await File.WriteAllTextAsync(app.EnvFile, "MAIL_SENDER_CONFIG_JSON={broken", TestContext.Current.CancellationToken);
        await WaitForLogAsync(app, "was not applied");
        Assert.Equal(HttpStatusCode.OK, (await client.SendMailAsync()).StatusCode);
    }

    private static async Task WaitForLogAsync(MailServiceApp app, string text)
    {
        for (var remaining = 150; !app.ReadLog().Contains(text, StringComparison.Ordinal); remaining--)
        {
            Assert.True(remaining > 0, $"'{text}' was not logged.");
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }
}
