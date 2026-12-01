using System.Text.RegularExpressions;

namespace transactionalsystem.Api;

/// <summary>
/// Error bodies of the service (gherkin-ai.config.json api.errors = "legacy").
/// problem: RFC 9457, application/problem+json: { type, title, status, detail, instance, code, traceId?, errors? }.
/// legacy: application/json: { detail, errors? }.
/// </summary>
public static partial class Problems
{
    public const string Style = "legacy";
    public const string ContentType = "application/problem+json";
    private const string TypeBase = "";
    private static readonly Dictionary<int, string> Titles = new() { [400] = "Bad Request", [401] = "Unauthorized", [403] = "Forbidden", [404] = "Not Found", [409] = "Conflict", [412] = "Precondition Failed", [422] = "Unprocessable Content", [428] = "Precondition Required", [429] = "Too Many Requests", [500] = "Internal Server Error", [502] = "Bad Gateway", [503] = "Service Unavailable", [504] = "Gateway Timeout" };
    private static readonly Dictionary<int, string> Codes = new() { [400] = "BAD_REQUEST", [401] = "UNAUTHENTICATED", [403] = "FORBIDDEN", [404] = "NOT_FOUND", [409] = "CONFLICT", [412] = "PRECONDITION_FAILED", [422] = "DOMAIN_RULE", [428] = "PRECONDITION_REQUIRED", [429] = "RATE_LIMITED", [500] = "INTERNAL", [502] = "UPSTREAM_ERROR", [503] = "UNAVAILABLE", [504] = "UPSTREAM_TIMEOUT" };

    public static bool IsProblem => Style == "problem";

    [GeneratedRegex("^[0-9a-f]{2}-([0-9a-f]{32})-[0-9a-f]{16}-[0-9a-f]{2}$", RegexOptions.IgnoreCase)]
    private static partial Regex Traceparent();

    /// <summary>An error response in the service's style; code null means the default code of the status.</summary>
    public static IResult Error(HttpRequest request, int status, string detail, string? code = null, object? errors = null)
    {
        if (!IsProblem)
            return errors is null ? Results.Json(new { detail }, statusCode: status) : Results.Json(new { detail, errors }, statusCode: status);
        var c = code ?? Codes.GetValueOrDefault(status, status >= 500 ? "INTERNAL" : "BAD_REQUEST");
        var body = new Dictionary<string, object?>
        {
            ["type"] = TypeBase.Length == 0 ? "about:blank" : $"{TypeBase}/{c.ToLowerInvariant().Replace('_', '-')}",
            ["title"] = Titles.GetValueOrDefault(status, "Error"),
            ["status"] = status,
            ["detail"] = detail,
            ["instance"] = request.Path.Value,
            ["code"] = c
        };
        if (request.Headers.TryGetValue("traceparent", out var tp) && Traceparent().Match(tp.ToString()) is { Success: true } m)
            body["traceId"] = m.Groups[1].Value.ToLowerInvariant();
        if (errors is not null) body["errors"] = errors;
        return Results.Json(body, contentType: ContentType, statusCode: status);
    }
}
