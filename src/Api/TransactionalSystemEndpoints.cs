using System.Text.Json;
using transactionalsystem.Api.Auth;
using transactionalsystem.Domain.Kernel;
using transactionalsystem.Runtime;

namespace transactionalsystem.Api;

/// <summary>POST /api/v1/transactional-system/{id}/{command} (process_transactional_system); GET /api/v1/transactional-system[/{id}].</summary>
// ghk:implements TransactionalSystem
public static class TransactionalSystemEndpoints
{
    private static readonly Dictionary<string, int> StatusCodes = new() { ["created"] = 202, ["replayed"] = 200, ["in-progress"] = 409 };

    private static JwtTenant.TokenClaims? Claims(HttpRequest request, IConfiguration config) =>
        JwtTenant.ClaimsFrom(request.Headers.Authorization.ToString(), config["Jwt:Secret"] ?? config["JWT_SECRET"]);

    private static IResult Unauthorized() => Results.Json(new { detail = "A valid bearer token with a tenant is required" }, statusCode: 401);

    /// <summary>A read the feature allows without a signed-in user: the default tenant (GHK_DEFAULT_TENANT), nobody's roles.</summary>
    private static JwtTenant.TokenClaims? Anonymous(bool publicRead) =>
        publicRead ? new JwtTenant.TokenClaims(Environment.GetEnvironmentVariable("GHK_DEFAULT_TENANT") is { Length: > 0 } t ? t : "default", null, [], []) : null;

    public static IEndpointRouteBuilder MapTransactionalSystemEndpoints(this IEndpointRouteBuilder app)
    {
        // The reads: the tenant's Transactional System aggregates (?field=value&page=&size=) and one by id.
        app.MapGet("/api/v1/transactional-system", async (HttpRequest request, CommandService commands, IConfiguration config) =>
        {
            if ((Claims(request, config) ?? Anonymous(false)) is not { } claims) return Unauthorized();
            var filters = request.Query.Where(q => q.Key is not ("page" or "size")).ToDictionary(q => q.Key, q => q.Value.ToString());
            int.TryParse(request.Query["page"], out var page);
            int.TryParse(request.Query["size"], out var size);
            try
            {
                return Results.Json(await commands.ListAsync(claims.Tenant, "TransactionalSystem", filters, page == 0 ? 1 : page, size == 0 ? 20 : size, new Caller(claims.Subject, claims.Roles, claims.Permissions)));
            }
            catch (ForbiddenException e)
            {
                return Results.Json(new { detail = e.Message }, statusCode: 403);
            }
        });
        app.MapGet("/api/v1/transactional-system/{id}", async (string id, HttpRequest request, CommandService commands, IConfiguration config) =>
        {
            if ((Claims(request, config) ?? Anonymous(false)) is not { } claims) return Unauthorized();
            try
            {
                var item = await commands.GetAsync(claims.Tenant, "TransactionalSystem", id, new Caller(claims.Subject, claims.Roles, claims.Permissions));
                return item is null ? Results.Json(new { detail = $"TransactionalSystem {id} was not found" }, statusCode: 404) : Results.Json(item);
            }
            catch (ForbiddenException e)
            {
                return Results.Json(new { detail = e.Message }, statusCode: 403);
            }
        });
        app.MapPost("/api/v1/transactional-system/{id}/{command}", async (string id, string command, HttpRequest request, CommandService commands, IConfiguration config) =>
        {
            if (Claims(request, config) is not { } claims) return Unauthorized();
            Dictionary<string, object?>? payload = null;
            if (request.ContentLength is > 0) payload = await request.ReadFromJsonAsync<Dictionary<string, object?>>();
            try
            {
                var result = await commands.HandleAsync(new CommandService.Request(
                    claims.Tenant, id, command, payload,
                    request.Headers.TryGetValue("Idempotency-Key", out var key) ? key.ToString() : null,
                    request.Headers.TryGetValue("traceparent", out var tp) ? tp.ToString() : null,
                    "TransactionalSystem", new Caller(claims.Subject, claims.Roles, claims.Permissions)));
                return Results.Json(result, statusCode: StatusCodes.GetValueOrDefault(result.Status, 200));
            }
            catch (ForbiddenException e)
            {
                return Results.Json(new { detail = e.Message }, statusCode: 403);
            }
            catch (DomainValidationException e)
            {
                return Results.Json(new { detail = e.Message, errors = e.Errors }, statusCode: 422);
            }
        });
        return app;
    }
}
