using System.Text.Json;
using transactionalsystem.Api.Auth;
using transactionalsystem.Domain.Kernel;
using transactionalsystem.Runtime;

namespace transactionalsystem.Api;

/// <summary>POST /api/v1/transactional-system/{id}/{command} (process_transactional_system); GET /api/v1/transactional-system[/{id}].</summary>
// ghk:implements TransactionalSystem
public static class TransactionalSystemEndpoints
{
    private static readonly Dictionary<string, int> StatusCodes = new() { ["created"] = 202, ["replayed"] = 200, ["in-progress"] = 409, ["key-reused"] = 422 };

    private static JwtTenant.TokenClaims? Claims(HttpRequest request, IConfiguration config) =>
        JwtTenant.ClaimsFrom(request.Headers.Authorization.ToString(), config["Jwt:Secret"] ?? config["JWT_SECRET"]);

    private static IResult Unauthorized(HttpRequest request) => Problems.Error(request, 401, "A valid bearer token with a tenant is required", "UNAUTHENTICATED");

    /// <summary>A read the feature allows without a signed-in user: the default tenant (GHK_DEFAULT_TENANT), nobody's roles.</summary>
    private static JwtTenant.TokenClaims? Anonymous(bool publicRead) =>
        publicRead ? new JwtTenant.TokenClaims(Environment.GetEnvironmentVariable("GHK_DEFAULT_TENANT") is { Length: > 0 } t ? t : "default", null, [], []) : null;

    public static IEndpointRouteBuilder MapTransactionalSystemEndpoints(this IEndpointRouteBuilder app)
    {
        // The reads: the tenant's Transactional System aggregates (?field=value&page=&size=) and one by id.
        app.MapGet("/api/v1/transactional-system", async (HttpRequest request, CommandService commands, IConfiguration config) =>
        {
            if ((Claims(request, config) ?? Anonymous(false)) is not { } claims) return Unauthorized(request);
            var filters = request.Query.Where(q => q.Key is not ("page" or "size")).ToDictionary(q => q.Key, q => q.Value.ToString());
            int.TryParse(request.Query["page"], out var page);
            int.TryParse(request.Query["size"], out var size);
            try
            {
                return Results.Json(await commands.ListAsync(claims.Tenant, "TransactionalSystem", filters, page == 0 ? 1 : page, size == 0 ? 20 : size, new Caller(claims.Subject, claims.Roles, claims.Permissions)));
            }
            catch (ForbiddenException e)
            {
                return Problems.Error(request, 403, e.Message, "FORBIDDEN");
            }
        });
        app.MapGet("/api/v1/transactional-system/{id}", async (string id, HttpRequest request, CommandService commands, IConfiguration config) =>
        {
            if ((Claims(request, config) ?? Anonymous(false)) is not { } claims) return Unauthorized(request);
            try
            {
                var item = await commands.GetAsync(claims.Tenant, "TransactionalSystem", id, new Caller(claims.Subject, claims.Roles, claims.Permissions));
                return item is null ? Problems.Error(request, 404, $"TransactionalSystem {id} was not found", "NOT_FOUND") : Results.Json(item);
            }
            catch (ForbiddenException e)
            {
                return Problems.Error(request, 403, e.Message, "FORBIDDEN");
            }
        });
        // Named queries (3.8.0 PD-05): none. A By<Field> query requires that filter.
        app.MapGet("/api/v1/transactional-system/queries/{name}", async (string name, HttpRequest request, CommandService commands, IConfiguration config) =>
        {
            string[] publicQueries = [];
            if ((Claims(request, config) ?? Anonymous(publicQueries.Contains(name))) is not { } claims) return Unauthorized(request);
            var filters = request.Query.Where(q => q.Key is not ("page" or "size")).ToDictionary(q => q.Key, q => q.Value.ToString());
            int.TryParse(request.Query["page"], out var page);
            int.TryParse(request.Query["size"], out var size);
            try
            {
                return Results.Json(await commands.QueryAsync(claims.Tenant, "TransactionalSystem", name, filters, page == 0 ? 1 : page, size == 0 ? 20 : size, new Caller(claims.Subject, claims.Roles, claims.Permissions)));
            }
            catch (ForbiddenException e)
            {
                return Problems.Error(request, 403, e.Message, "FORBIDDEN");
            }
            catch (NotFoundException e)
            {
                return Problems.Error(request, 404, e.Message, "NOT_FOUND");
            }
            catch (DomainValidationException e)
            {
                return Problems.Error(request, 422, e.Message, e.Errors is null ? "DOMAIN_RULE" : "VALIDATION", e.Errors);
            }
        });
        app.MapPost("/api/v1/transactional-system/{id}/{command}", async (string id, string command, HttpRequest request, CommandService commands, IConfiguration config) =>
        {
            if (Claims(request, config) is not { } claims) return Unauthorized(request);
            Dictionary<string, object?>? payload = null;
            if (request.ContentLength is > 0) payload = await request.ReadFromJsonAsync<Dictionary<string, object?>>();
            try
            {
                var result = await commands.HandleAsync(new CommandService.Request(
                    claims.Tenant, id, command, payload,
                    request.Headers.TryGetValue("Idempotency-Key", out var key) ? key.ToString() : null,
                    request.Headers.TryGetValue("traceparent", out var tp) ? tp.ToString() : null,
                    "TransactionalSystem", new Caller(claims.Subject, claims.Roles, claims.Permissions)));
                // RFC 9457: a request still in progress is a problem, not a command result.
                if (result.Status == "in-progress" && Problems.IsProblem)
                    return Problems.Error(request, 409, "A request with this Idempotency-Key is still in progress", "IDEMPOTENCY_IN_PROGRESS");
                // 3.8.0 PD-02: the same Idempotency-Key with another body.
                if (result.Status == "key-reused" && Problems.IsProblem)
                    return Problems.Error(request, 422, "This Idempotency-Key was used with another request body", "IDEMPOTENCY_KEY_REUSED");
                return Results.Json(result, statusCode: StatusCodes.GetValueOrDefault(result.Status, 200));
            }
            catch (ForbiddenException e)
            {
                return Problems.Error(request, 403, e.Message, "FORBIDDEN");
            }
            catch (NotFoundException e)
            {
                // Another owner's aggregate (BOLA): not found, so its existence is not revealed.
                return Problems.Error(request, 404, e.Message, "NOT_FOUND");
            }
            catch (DomainValidationException e)
            {
                return Problems.Error(request, 422, e.Message, e.Errors is null ? "DOMAIN_RULE" : "VALIDATION", e.Errors);
            }
        });
        return app;
    }
}
