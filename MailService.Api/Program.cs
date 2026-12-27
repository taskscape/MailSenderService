using System.Diagnostics;
using System.Net;
using MailService.Api.Configuration;
using MailService.Api.Endpoints;
using MailService.Api.Infrastructure;
using MailService.Api.Outbox;
using MailService.Api.Services;
using Microsoft.AspNetCore.HttpOverrides;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;

// Time after the last possible attempt in which results are saved.
const int ShutdownMarginSeconds = 10;

Logger? logger = null;
try
{
    var builder = WebApplication.CreateBuilder(args);
    var options = builder.Configuration.GetSection(MailServiceOptions.SectionName).Get<MailServiceOptions>() ?? new MailServiceOptions();
    var dataDirectory = DataDirectory.Resolve(options.DataDirectory, builder.Environment.ContentRootPath);

    if (args is [ConfigurationCheck.Command])
    {
        return ConfigurationCheck.Run(dataDirectory);
    }

    dataDirectory.EnsureWritable();

    var logProviders = new LoggerProviderCollection();
    logger = LocalFileLogging.CreateLogger(builder.Environment, builder.Configuration, dataDirectory.Logs, logProviders);
    // The default console and debug providers would duplicate what Serilog already writes.
    builder.Logging.ClearProviders();
    // Passing the collection is what forwards log events to exporters registered later, such as Application Insights.
    builder.Services.AddSerilog(logger, dispose: false, providers: logProviders);

    var apiKey = ApiKey.FromEnvironment();
    var secrets = EnvFileReader.Load(dataDirectory.EnvFile);

    logger.Information("Data directory: {DataDirectory}.", dataDirectory.Root);
    logger.Information("Loaded {SenderCount} senders.", secrets.SenderByEmail.Count);
    logger.Information("Remote telemetry destination: {TelemetryDestination}.", secrets.Telemetry.Describe());
    foreach (var warning in secrets.Warnings)
    {
        logger.Warning("Configuration: {Warning}", warning);
    }

    if (apiKey.IsShort)
    {
        logger.Warning("The API key in {Variable} is short. Use at least 32 random characters.", ApiKey.VariableName);
    }

    builder.Services.AddOptions<MailServiceOptions>()
        .BindConfiguration(MailServiceOptions.SectionName)
        .ValidateDataAnnotations()
        .ValidateOnStart();
    builder.Services.Configure<HostOptions>(host =>
        host.ShutdownTimeout = TimeSpan.FromSeconds(options.AttemptTimeoutSeconds + ShutdownMarginSeconds));
    builder.Services.Configure<ForwardedHeadersOptions>(forwarded =>
    {
        forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        forwarded.KnownProxies.Clear();
        forwarded.KnownIPNetworks.Clear();
        foreach (var proxy in options.TrustedProxies)
        {
            forwarded.KnownProxies.Add(IPAddress.Parse(proxy));
        }
    });

    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddSingleton(dataDirectory);
    builder.Services.AddSingleton(apiKey);
    builder.Services.AddSingleton(new ConfigurationStore(dataDirectory, secrets));
    builder.Services.AddHostedService<ConfigurationReloadService>();

    builder.Services.AddSingleton<IEmailProvider, SmtpEmailProvider>();
    builder.Services.AddSingleton<IEmailProvider, AmazonSesEmailProvider>();
    builder.Services.AddSingleton<IEmailProvider, AzureEmailProvider>();

    builder.Services.AddSingleton<OutboxStore>();
    builder.Services.AddSingleton<MailTelemetry>();
    builder.Services.AddSingleton<OutboxWorker>();
    builder.Services.AddHostedService(services => services.GetRequiredService<OutboxWorker>());
    builder.Services.AddHostedService<OutboxMaintenance>();

    builder.Services.AddSingleton<RequestLimiter>();
    builder.Services.AddSingleton<ApiKeyAuthenticator>();
    builder.Services.AddSingleton<SendEmailRequestValidator>();
    builder.Services.AddOpenApi();
    // The same id as in the log files, so that support can search for what a caller reports.
    builder.Services.AddProblemDetails(problems => problems.CustomizeProblemDetails = context =>
        context.ProblemDetails.Extensions["traceId"] = Activity.Current?.TraceId.ToString() ?? context.HttpContext.TraceIdentifier);
    builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
    builder.Services.AddHealthChecks().AddCheck<OutboxHealthCheck>("outbox");
    builder.Services.AddConfiguredTelemetry(builder.Environment, secrets.Telemetry);

    var app = builder.Build();
    app.Services.GetRequiredService<OutboxStore>().Initialize();

    if (options.TrustedProxies.Count > 0)
    {
        app.UseForwardedHeaders();
    }

    // Outside the exception handler, so an exception is logged once with its details and the request line only shows the status.
    app.UseSerilogRequestLogging(logging =>
    {
        logging.Logger = logger;
        logging.MessageTemplate = "HTTP {RequestMethod} {RequestPath} from {RemoteAddress} responded {StatusCode} in {Elapsed:0} ms";
        logging.EnrichDiagnosticContext = (diagnostics, context) => diagnostics.Set("RemoteAddress", context.Connection.RemoteIpAddress);
        logging.GetLevel = (context, _, exception) =>
            exception is not null || context.Response.StatusCode >= 500 ? LogEventLevel.Error
            : context.Request.Path.StartsWithSegments("/health") ? LogEventLevel.Debug
            : LogEventLevel.Information;
    });
    app.UseExceptionHandler();
    app.UseHttpsRequirement();

    if (app.Environment.IsDevelopment())
    {
        app.MapOpenApi();
    }

    // Live: the process answers. Ready: messages can be accepted.
    app.MapHealthChecks("/health/live", new() { Predicate = _ => false });
    app.MapHealthChecks("/health/ready");
    app.MapMailEndpoints();

    app.Run();
    return 0;
}
catch (Exception ex)
{
    logger?.Fatal(ex, "MailService.Api terminated unexpectedly.");
    StartupFailureLog.Write(ex);
    throw;
}
finally
{
    // Last, so that everything logged during shutdown is still written.
    logger?.Dispose();
}
