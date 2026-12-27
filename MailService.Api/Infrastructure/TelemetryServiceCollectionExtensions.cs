using Azure.Monitor.OpenTelemetry.AspNetCore;
using MailService.Api.Configuration;
using MailService.Api.Outbox;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace MailService.Api.Infrastructure;

public static class TelemetryServiceCollectionExtensions
{
    /// <summary>
    /// Configures the one remote telemetry destination: Application Insights, then OTLP, then Zipkin.
    /// </summary>
    /// <param name="services">Service collection to configure.</param>
    /// <param name="environment">Host environment used for OpenTelemetry resource metadata.</param>
    /// <param name="telemetryConfiguration">Optional telemetry destinations loaded from configuration.</param>
    /// <returns>The configured service collection.</returns>
    public static IServiceCollection AddConfiguredTelemetry(
        this IServiceCollection services,
        IHostEnvironment environment,
        TelemetryConfiguration telemetryConfiguration)
    {
        if (telemetryConfiguration.HasApplicationInsights)
        {
            // Azure Monitor exports traces, metrics and logs. Logs reach it through Serilog's provider sink.
            AddOpenTelemetry(services, environment)
                .UseAzureMonitor(options => options.ConnectionString = telemetryConfiguration.ApplicationInsightsConnectionString);
        }
        else if (telemetryConfiguration.OtlpEndpoint is not null)
        {
            WithRequestTracing(AddOpenTelemetry(services, environment))
                .UseOtlpExporter(
                    telemetryConfiguration.OtlpOverHttp ? OtlpExportProtocol.HttpProtobuf : OtlpExportProtocol.Grpc,
                    telemetryConfiguration.OtlpEndpoint);
        }
        else if (telemetryConfiguration.ZipkinEndpoint is not null)
        {
            WithRequestTracing(AddOpenTelemetry(services, environment))
#pragma warning disable CS0618 // Kept for existing deployments; startup logs a deprecation warning.
                .WithTracing(tracing => tracing.AddZipkinExporter(options => options.Endpoint = telemetryConfiguration.ZipkinEndpoint));
#pragma warning restore CS0618
        }

        return services;
    }

    private static OpenTelemetryBuilder AddOpenTelemetry(IServiceCollection services, IHostEnvironment environment) =>
        services
            .AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(
                serviceName: environment.ApplicationName,
                serviceInstanceId: Environment.MachineName))
            .WithTracing(tracing => tracing.AddSource(MailTelemetry.Name))
            .WithMetrics(metrics => metrics.AddMeter(MailTelemetry.Name));

    private static OpenTelemetryBuilder WithRequestTracing(OpenTelemetryBuilder builder) =>
        builder.WithTracing(tracing => tracing
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation());
}
