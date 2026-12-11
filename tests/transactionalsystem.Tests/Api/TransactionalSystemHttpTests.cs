using System.Net;
using System.Net.Http.Json;
using transactionalsystem.Api.Auth;
using transactionalsystem.Runtime;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Xunit;

namespace transactionalsystem.Tests.Api;

/// <summary>HTTP contract of the application layer against PostgreSQL (needs DATABASE_URL).</summary>
[Trait("Category", "Integration")]
// One collection: the HTTP tests of every feature migrate the same (public) schema, so they run one at a time.
[Collection("HttpApplicationLayer")]
public sealed class TransactionalSystemHttpTests : IAsyncLifetime
{
    private const string Secret = "integration-test-secret-with-32-chars!";
    private readonly WebApplicationFactory<Program> _factory = new WebApplicationFactory<Program>()
        // The relay is off here: its publish activities would mix with the runtime tests' trace assertions.
        .WithWebHostBuilder(b => b.UseSetting("Jwt:Secret", Secret).UseSetting("Outbox:RelayEnabled", "false"));
    private NpgsqlDataSource _db = null!;

    public async Task InitializeAsync()
    {
        _db = Connections.FromUrl(Environment.GetEnvironmentVariable("DATABASE_URL")!);
        await Schema.MigrateAsync(_db);
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _db.DisposeAsync();
    }

    /// <summary>Every role the feature names: the token of a user allowed to do everything.</summary>
    private static readonly string[] Roles = [];
    private static readonly string[] CommandRoles = [];
    private static readonly string[] Required = [];
    /// <summary>A payload that passes the command's rules, and what the reads return of it.</summary>
    private static readonly Dictionary<string, object?> Payload = new();
    private static readonly Dictionary<string, object?> Visible = new();

    // A subject too: the features with @owner give what a caller creates to its sub.
    private static string Bearer(string? tenant, string secret = Secret, string[]? roles = null, string sub = "it-user") =>
        "Bearer " + JwtTenant.Sign(tenant is null ? new Dictionary<string, object> { ["sub"] = "u1" } : new Dictionary<string, object> { [JwtTenant.TenantClaim] = tenant, ["roles"] = roles ?? Roles, ["sub"] = sub }, secret);

    private Task<HttpResponseMessage> Post(string path, params (string Name, string Value)[] headers) => PostBody(path, Payload, headers);

    private async Task<HttpResponseMessage> PostBody(string path, object body, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        return await _factory.CreateClient().SendAsync(request);
    }

    private async Task<HttpResponseMessage> Get(string path, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        return await _factory.CreateClient().SendAsync(request);
    }

    [Fact]
    public async Task Rejects_requests_without_a_valid_token_and_never_trusts_X_Tenant_Id()
    {
        var path = $"/api/v1/transactional-system/{Guid.NewGuid()}/process_transactional_system";
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(path, ("X-Tenant-Id", "acme"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(path, ("Authorization", Bearer(null)))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(path, ("Authorization", Bearer("acme", "wrong-secret")))).StatusCode);
    }

    [Fact]
    public async Task Runs_a_command_into_the_outbox_for_the_token_tenant_idempotently()
    {
        var tenant = $"tenant-{Guid.NewGuid()}";
        var id = Guid.NewGuid().ToString();
        var path = $"/api/v1/transactional-system/{id}/process_transactional_system";
        var headers = new[] { ("Authorization", Bearer(tenant)), ("Idempotency-Key", Guid.NewGuid().ToString()), ("X-Tenant-Id", "someone-else") };
        Assert.Equal(HttpStatusCode.Accepted, (await Post(path, headers)).StatusCode);
        var replay = await Post(path, headers);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Contains("replayed", await replay.Content.ReadAsStringAsync());

        await using var cmd = _db.CreateCommand("SELECT tenant_id FROM ghk_outbox WHERE aggregate_id = $1");
        cmd.Parameters.AddWithValue(id);
        Assert.Equal(tenant, await cmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Answers_404_to_an_unknown_command()
    {
        var response = await Post($"/api/v1/transactional-system/{Guid.NewGuid()}/no_such_command", ("Authorization", Bearer("acme")));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Reads_back_what_the_commands_wrote_for_the_token_tenant_only()
    {
        var tenant = $"tenant-{Guid.NewGuid()}";
        var id = Guid.NewGuid().ToString();
        Assert.Equal(HttpStatusCode.Accepted, (await Post($"/api/v1/transactional-system/{id}/process_transactional_system", ("Authorization", Bearer(tenant)))).StatusCode);
        var one = await Get($"/api/v1/transactional-system/{id}", ("Authorization", Bearer(tenant)));
        Assert.Equal(HttpStatusCode.OK, one.StatusCode);
        var item = await one.Content.ReadFromJsonAsync<Dictionary<string, System.Text.Json.JsonElement>>();
        Assert.Equal(id, item!["id"].GetString());
        foreach (var (k, v) in Visible) Assert.Equal(System.Text.Json.JsonSerializer.Serialize(v), item[k].GetRawText());
        var page = await (await Get("/api/v1/transactional-system?size=200", ("Authorization", Bearer(tenant)))).Content.ReadAsStringAsync();
        Assert.Contains(id, page);
        Assert.Equal(HttpStatusCode.NotFound, (await Get($"/api/v1/transactional-system/{id}", ("Authorization", Bearer($"other-{tenant}")))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/api/v1/transactional-system")).StatusCode);
    }

    [Fact]
    public async Task Rejects_a_payload_that_breaks_the_fields_with_422_and_the_fields()
    {
        if (Required.Length == 0) return;
        var response = await PostBody($"/api/v1/transactional-system/{Guid.NewGuid()}/process_transactional_system", new Dictionary<string, object>(), ("Authorization", Bearer("acme")));
        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        Assert.Contains($"\"{Required[0]}\"", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Answers_403_when_the_token_lacks_the_role_the_feature_requires()
    {
        if (CommandRoles.Length == 0) return;
        var response = await Post($"/api/v1/transactional-system/{Guid.NewGuid()}/process_transactional_system", ("Authorization", Bearer("acme", roles: [])));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }


}
