using Azure.Monitor.OpenTelemetry.AspNetCore;
using MailService.Api.Configuration;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace MailService.Api.Infrastructure;

// Reason: Zipkin support is intentionally retained for existing deployments even though the exporter is deprecated upstream.
#pragma warning disable CS0618

public static class TelemetryServiceCollectionExtensions
{
    /// <summary>
    /// Configures remote telemetry from optional configuration, preferring Application Insights over Zipkin when both are present.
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
            // Reason: Azure Monitor exports traces, spans, metrics, and logs to Application Insights and must win over Zipkin when both exist.
            services
                .AddOpenTelemetry()
                .ConfigureResource(resource => ConfigureServiceResource(resource, environment))
                .UseAzureMonitor(options =>
                {
                    options.ConnectionString = telemetryConfiguration.ApplicationInsightsConnectionString;
                });

            return services;
        }

        if (telemetryConfiguration.ZipkinEndpoint is not null)
        {
            // Reason: Zipkin is only a trace/span backend, so local Serilog files remain the log destination in this mode.
            services
                .AddOpenTelemetry()
                .ConfigureResource(resource => ConfigureServiceResource(resource, environment))
                .WithTracing(tracing => tracing
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddZipkinExporter(options =>
                    {
                        options.Endpoint = telemetryConfiguration.ZipkinEndpoint;
                    }));
        }

        return services;
    }

    /// <summary>
    /// Adds stable service identity metadata to every OpenTelemetry signal.
    /// </summary>
    /// <param name="resourceBuilder">OpenTelemetry resource builder.</param>
    /// <param name="environment">Host environment used to name the service instance.</param>
    private static void ConfigureServiceResource(ResourceBuilder resourceBuilder, IHostEnvironment environment)
    {
        resourceBuilder.AddService(
            serviceName: environment.ApplicationName,
            serviceInstanceId: Environment.MachineName);
    }
}

#pragma warning restore CS0618
