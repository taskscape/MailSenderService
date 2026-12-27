using MailService.Api.Endpoints;
using Microsoft.AspNetCore.Diagnostics;

namespace MailService.Api.Infrastructure;

/// <summary>
/// Turns exceptions that no endpoint handled into ProblemDetails responses and logs each of them once.
/// </summary>
public sealed class GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        IResult result;
        if (exception is BadHttpRequestException badRequest)
        {
            logger.LogWarning("Rejected malformed request to {Path}: {Reason}", httpContext.Request.Path, badRequest.Message);
            result = ApiProblem.Create(badRequest.StatusCode, "malformed_request", "The request could not be read.");
        }
        else
        {
            logger.LogError(exception, "Unhandled exception while processing {Path}.", httpContext.Request.Path);
            result = ApiProblem.Create(StatusCodes.Status500InternalServerError, "internal_error", "Unhandled server error.");
        }

        await result.ExecuteAsync(httpContext).ConfigureAwait(false);
        return true;
    }
}
