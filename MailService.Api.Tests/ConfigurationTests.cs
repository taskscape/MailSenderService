using MailService.Api.Configuration;
using MailService.Api.Infrastructure;
using MailService.Api.Tests.Support;

namespace MailService.Api.Tests;

public sealed class ConfigurationTests : IDisposable
{
    private const string ValidSmtp = """{"a@b.test":{"provider":"smtp","smtp":{"host":"localhost","port":25}}}""";

    private readonly string directory = MailServiceApp.CreateTemporaryDirectory();

    private string EnvFile => Path.Combine(directory, ".env");

    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Theory]
    [InlineData("""{"a@b.test":{"provider":"Smtp","smtp":{"host":"h","port":99999}}}""", "between 1 and 65535")]
    [InlineData("""{"a@b.test":{"provider":"Smtp","smtp":{"host":"h","user":"x"}}}""", "a@b.test")]
    [InlineData("""{"a@b.test":{"provider":"Pigeon","smtp":{"host":"h"}}}""", "Supported providers")]
    [InlineData("""{"a@b.test":{"provider":"AmazonSes","amazonSes":{"region":"not-a-region"}}}""", "not-a-region")]
    [InlineData("""{"a@b.test":{"provider":"Smtp","amazonSes":{"region":"eu-west-1"}}}""", "no smtp configuration")]
    [InlineData("""{"a@b.test":{"smtp":{"host":"h"}}}""", "Provider is required")]
    [InlineData("""{"A@b.test":{"provider":"Smtp","smtp":{"host":"h"}},"a@b.test":{"provider":"Smtp","smtp":{"host":"h"}}}""", "duplicate")]
    [InlineData("{'a':1}", "MAIL_SENDER_CONFIG_JSON is not valid JSON")]
    [InlineData("{}", "at least one sender")]
    public void Invalid_sender_configuration_is_explained(string json, string expected)
    {
        File.WriteAllText(EnvFile, $"MAIL_SENDER_CONFIG_JSON={json}");

        var exception = Assert.Throws<InvalidOperationException>(() => EnvFileReader.Load(EnvFile));

        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ZIPKIN_ENDPOINT=ftp://x/y")]
    [InlineData("OTEL_EXPORTER_OTLP_ENDPOINT=localhost:4317")]
    [InlineData("OTEL_EXPORTER_OTLP_PROTOCOL=carrier-pigeon")]
    public void Invalid_telemetry_settings_are_rejected(string line)
    {
        File.WriteAllLines(EnvFile, [$"MAIL_SENDER_CONFIG_JSON={ValidSmtp}", line]);

        Assert.Throws<InvalidOperationException>(() => EnvFileReader.Load(EnvFile));
    }

    [Fact]
    public void Ignored_and_repeated_lines_are_reported_without_their_content()
    {
        File.WriteAllLines(EnvFile, ["secret-fragment", $"MAIL_SENDER_CONFIG_JSON={ValidSmtp}", $"MAIL_SENDER_CONFIG_JSON={ValidSmtp}"]);

        var warnings = EnvFileReader.Load(EnvFile).Warnings;

        Assert.Equal(2, warnings.Count);
        Assert.Contains("Line 1", warnings[0], StringComparison.Ordinal);
        Assert.Contains("Line 3", warnings[1], StringComparison.Ordinal);
        Assert.DoesNotContain(warnings, warning => warning.Contains("secret-fragment", StringComparison.Ordinal));
    }

    [Fact]
    public void Example_file_is_valid()
    {
        var example = Path.Combine(AppContext.BaseDirectory, ".env.example");

        Assert.Equal(EmailProviderKind.Smtp, Assert.Single(EnvFileReader.Load(example).SenderByEmail).Value.Provider);
    }

    [Fact]
    public void Newer_aws_regions_are_accepted()
    {
        File.WriteAllText(EnvFile, """MAIL_SENDER_CONFIG_JSON={"a@b.test":{"provider":"AmazonSes","amazonSes":{"region":"eu-newplace-7"}}}""");

        Assert.Single(EnvFileReader.Load(EnvFile).SenderByEmail);
    }

    [Theory]
    [InlineData(null, "is not set")]
    [InlineData("   ", "is not set")]
    [InlineData("short", "at least 10 characters")]
    [InlineData("two words here", "without spaces")]
    [InlineData("zażółć-gęślą-jaźń", "non-ASCII")]
    public void Unusable_api_key_is_explained_without_showing_it(string? value, string expected)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => ApiKey.Parse(value));

        Assert.Contains("MAIL_SENDER_API_KEY", exception.Message, StringComparison.Ordinal);
        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
        Assert.True(string.IsNullOrWhiteSpace(value) || !exception.Message.Contains(value, StringComparison.Ordinal));
    }

    [Fact]
    public void Api_key_matches_only_itself()
    {
        // The older keys have ten characters and must keep working.
        var key = ApiKey.Parse(" A1b2C3d4E5 ");

        Assert.True(key.Matches("A1b2C3d4E5"));
        Assert.True(key.IsShort);
        Assert.False(key.Matches("a1b2c3d4e5"));
        Assert.False(key.Matches("A1b2C3d4E"));
        Assert.False(key.Matches(""));
        Assert.False(key.Matches(null));
        Assert.False(ApiKey.Parse(new string('x', 32)).IsShort);
    }

    [Fact]
    public void Configuration_check_reports_whether_the_service_can_start()
    {
        var data = DataDirectory.Resolve(directory, directory);
        Assert.Equal(1, ConfigurationCheck.Run(data));

        File.WriteAllText(EnvFile, $"MAIL_SENDER_CONFIG_JSON={ValidSmtp}");
        Assert.Equal(0, ConfigurationCheck.Run(data));
    }
}
