using MailService.Api.Configuration;
using MailService.Api.Endpoints;
using Microsoft.Extensions.Options;

namespace MailService.Api.Infrastructure;

public static class HttpsRequirement
{
    /// <summary>
    /// Rejects API calls over plain HTTP. A redirect would come too late: the key has then already been sent unencrypted.
    /// Health checks stay available over HTTP.
    /// </summary>
    public static void UseHttpsRequirement(this WebApplication app)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(HttpsRequirement));
        if (!app.Services.GetRequiredService<IOptions<MailServiceOptions>>().Value.RequireHttps)
        {
            if (!app.Environment.IsDevelopment())
            {
                logger.LogWarning("MailService:RequireHttps is off. API keys and messages can be read by anyone on the network path.");
            }

            return;
        }

        app.UseHsts();
        app.UseWhen(
            context => !context.Request.IsHttps && context.Request.Path.StartsWithSegments("/api"),
            branch => branch.Run(async context =>
            {
                logger.LogWarning("Rejected plain HTTP request from {RemoteAddress}.", context.Connection.RemoteIpAddress);
                await ApiProblem.Create(StatusCodes.Status403Forbidden, "https_required", "This API is only available over HTTPS.")
                    .ExecuteAsync(context).ConfigureAwait(false);
            }));
    }
}
