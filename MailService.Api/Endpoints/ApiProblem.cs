using Microsoft.AspNetCore.Mvc;

namespace MailService.Api.Endpoints;

/// <summary>
/// Creates the one error format of the API: ProblemDetails with a stable "code". The "traceId" is added in Program.cs.
/// </summary>
public static class ApiProblem
{
    public static IResult Create(
        int statusCode,
        string code,
        string detail,
        TimeSpan? retryAfter = null,
        IReadOnlyDictionary<string, object?>? extensions = null) =>
        new ProblemResult(statusCode, code, detail, retryAfter, extensions);

    private sealed class ProblemResult(
        int statusCode,
        string code,
        string detail,
        TimeSpan? retryAfter,
        IReadOnlyDictionary<string, object?>? extensions) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            if (retryAfter is not null)
            {
                httpContext.Response.Headers.RetryAfter =
                    Math.Max(1, (int)Math.Ceiling(retryAfter.Value.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            var problem = new ProblemDetails { Status = statusCode, Detail = detail };
            problem.Extensions["code"] = code;
            foreach (var (name, value) in extensions ?? new Dictionary<string, object?>())
            {
                problem.Extensions[name] = value;
            }

            return Results.Problem(problem).ExecuteAsync(httpContext);
        }
    }
}
