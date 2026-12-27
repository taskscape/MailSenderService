using System.Collections.Concurrent;
using MailService.Api.Configuration;
using MailService.Api.Outbox;
using Microsoft.Extensions.Options;

namespace MailService.Api.Endpoints;

/// <summary>
/// Checks the API key of a request.
/// </summary>
public sealed class ApiKeyAuthenticator(
    ApiKey apiKey,
    RequestLimiter limiter,
    MailTelemetry telemetry,
    IOptions<MailServiceOptions> options,
    ILogger<ApiKeyAuthenticator> logger)
{
    public const string HeaderName = "X-Api-Key";
    private const string BearerPrefix = "Bearer ";

    private readonly ConcurrentDictionary<string, bool> addressesUsingBodyKey = new(StringComparer.Ordinal);

    public static string? ReadHeaderKey(HttpRequest request)
    {
        if (request.Headers.TryGetValue(HeaderName, out var headerKey))
        {
            return headerKey.ToString();
        }

        var authorization = request.Headers.Authorization.ToString();
        return authorization.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase) ? authorization[BearerPrefix.Length..] : null;
    }

    /// <summary>
    /// Accepts or refuses a key. A valid key always passes, so one misconfigured application cannot lock out others at the same address.
    /// </summary>
    /// <returns>Null when the key is valid, otherwise the response to return.</returns>
    public IResult? Authenticate(HttpContext httpContext, string? candidate, bool fromBody = false)
    {
        var remoteAddress = GetRemoteAddress(httpContext);
        var isValid = apiKey.Matches(candidate);
        if (isValid && (!fromBody || options.Value.AllowApiKeyInBody))
        {
            if (fromBody && addressesUsingBodyKey.TryAdd(remoteAddress, true))
            {
                logger.LogWarning(
                    "An application at {RemoteAddress} sends the API key in the request body. It should use the {Header} header.",
                    remoteAddress,
                    HeaderName);
            }

            return null;
        }

        if (limiter.TryAcquireFailedLogin(remoteAddress) is { } retryAfter)
        {
            // Not logged individually: the entries below already show the address, and a flood would fill the disk.
            telemetry.RecordRejectedRequest("too_many_failed_logins");
            return ApiProblem.Create(
                StatusCodes.Status429TooManyRequests, "too_many_failed_logins", "Too many requests with an invalid API key.", retryAfter);
        }

        telemetry.RecordRejectedRequest("access_denied");
        logger.LogWarning(
            "Rejected request from {RemoteAddress}: {Reason}.",
            remoteAddress,
            string.IsNullOrWhiteSpace(candidate) ? "no API key"
                : isValid ? "API key sent in the request body, which is turned off"
                : "wrong API key");
        return ApiProblem.Create(StatusCodes.Status401Unauthorized, "access_denied", "Access denied.");
    }

    public static string GetRemoteAddress(HttpContext httpContext) => httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}
