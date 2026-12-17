using System.Diagnostics;
using System.Text.Json;
using transactionalsystem.Domain.Kernel;
using Npgsql;

namespace transactionalsystem.Runtime;

/// <summary>
/// Executes a command in one transaction: idempotency claim, aggregate load (FOR UPDATE), domain
/// logic, aggregate save and outbox insert. A domain error rolls back everything.
/// </summary>
public sealed class CommandService
{
    /// <summary>Aggregate type used when a request does not name one.</summary>
    public const string DefaultAggregate = "TransactionalSystem";

    /// <summary>The new state of an aggregate after a command, and the recorded event.</summary>
    private sealed record Applied(string State, long Version, string EventType, long EventVersion, object Event);

    /// <summary>Every aggregate of this service: (id, state?, version, command, payload) -> applied command.</summary>
    private static readonly Dictionary<string, Func<string, string?, long, string, IReadOnlyDictionary<string, object?>?, Applied>> Aggregates = new()
    {
        ["TransactionalSystem"] = (id, state, version, command, payload) =>
        {
            var aggregate = state is null ? new TransactionalSystemAggregate(id) : TransactionalSystemAggregate.Restore(id, state, version);
            var cmd = new TransactionalSystemCommand(id, payload);
            TransactionalSystemDomainEvent @event = command switch
            {
                "process_transactional_system" => aggregate.ProcessTransactionalSystem(cmd),
                _ => throw new NotFoundException($"Unknown command {command}")
            };
            return new Applied(aggregate.State, aggregate.Version, @event.Type, @event.Version, @event);
        },
    };

    /// <summary>AggregateType: the feature's aggregate (e.g. TransactionalSystem); null means DefaultAggregate.</summary>
    /// <summary>Caller: the roles and permissions of the token, checked against the command's contract when given.</summary>
    public sealed record Request(string TenantId, string AggregateId, string Command, IReadOnlyDictionary<string, object?>? Payload = null, string? IdempotencyKey = null, string? Traceparent = null, string? AggregateType = null, Caller? Caller = null)
    {
        public string Type => string.IsNullOrWhiteSpace(AggregateType) ? DefaultAggregate : AggregateType;
    }

    public sealed record Result(string Status, string AggregateId, string? EventType = null, long? Version = null);

    /// <summary>
    /// 3.8.0 PD-02: the fingerprint of a command's body (keys sorted), kept with its Idempotency-Key. The same key with
    /// another body is refused (key-reused, 422) instead of answering the first request's result.
    /// </summary>
    public static string BodyFingerprint(IReadOnlyDictionary<string, object?>? payload)
    {
        static System.Text.Json.Nodes.JsonNode? Sorted(System.Text.Json.Nodes.JsonNode? node) => node switch
        {
            System.Text.Json.Nodes.JsonObject o => new System.Text.Json.Nodes.JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
            System.Text.Json.Nodes.JsonArray a => new System.Text.Json.Nodes.JsonArray(a.Select(Sorted).ToArray()),
            _ => node?.DeepClone()
        };
        var canonical = Sorted(JsonSerializer.SerializeToNode(payload ?? new Dictionary<string, object?>()))?.ToJsonString() ?? "{}";
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical)))[..32].ToLowerInvariant();
    }

    public sealed record Snapshot(string State, long Version);

    /// <summary>A page of the reads: each item has id, state, version and the fields its commands wrote.</summary>
    public sealed record ListResult(IReadOnlyList<Dictionary<string, object?>> Items, int Page, int Size, long Total);

    private static readonly System.Text.RegularExpressions.Regex FieldName = new("^[A-Za-z_][A-Za-z0-9_]*$");

    private readonly NpgsqlDataSource _db;
    private readonly string _s;

    public CommandService(NpgsqlDataSource db, string? schema = null)
    {
        _db = db;
        _s = Schema.Name(schema);
    }

    /// <summary>The RED metrics of the commands (K-11): meter "ghk.runtime", exported by AddServiceTelemetry.</summary>
    public static readonly System.Diagnostics.Metrics.Meter Meter = new("ghk.runtime");
    private static readonly System.Diagnostics.Metrics.Counter<long> Commands = Meter.CreateCounter<long>("ghk.commands", "{command}", "Commands handled, by aggregate type, command and outcome");
    private static readonly System.Diagnostics.Metrics.Histogram<double> Duration = Meter.CreateHistogram<double>("ghk.command.duration", "s", "Time to handle a command");

    /// <summary>
    /// Runs a command and records ghk.commands (by aggregate.type, command and outcome: created, replayed, in_progress,
    /// rejected, forbidden, not_found, error) and ghk.command.duration (seconds).
    /// </summary>
    /// <summary>3.8.0 S-07: an Idempotency-Key replays only the same command on the same aggregate.</summary>
    private static Request Scoped(Request r) => r.IdempotencyKey is { Length: > 0 } k ? r with { IdempotencyKey = $"{r.Type}|{r.AggregateId}|{r.Command}|{k}" } : r;

    public async Task<Result> HandleAsync(Request req, CancellationToken ct = default)
    {
        var started = Stopwatch.GetTimestamp();
        var outcome = "error";
        try
        {
            var result = await RunAsync(Scoped(req), ct);
            outcome = result.Status.Replace('-', '_');
            return result;
        }
        catch (Exception e)
        {
            outcome = e switch { ForbiddenException => "forbidden", NotFoundException => "not_found", DomainValidationException => "rejected", _ => "error" };
            throw;
        }
        finally
        {
            var tags = new TagList { { "aggregate.type", req.Type }, { "command", req.Command }, { "outcome", outcome } };
            Commands.Add(1, tags);
            Duration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
        }
    }

    private async Task<Result> RunAsync(Request req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.TenantId)) throw new DomainValidationException("TenantId is required");
        var op = Contracts.Command(req.Type, req.Command);
        Contracts.Authorize(op, req.Caller, $"{req.Type}.{req.Command}");
        // Fields starting with _ belong to the service (the identity's password hash): a command never writes them.
        var payload = (req.Payload ?? new Dictionary<string, object?>()).Where(kv => !kv.Key.StartsWith('_')).ToDictionary(kv => kv.Key, kv => kv.Value);
        Contracts.Validate(op, payload);
        Contracts.NormalizeMoney(op, payload);
        req = req with { Payload = payload };
        using var activity = Telemetry.Source.StartActivity($"{req.Type}.{req.Command}", ActivityKind.Internal, Telemetry.ParentFrom(req.Traceparent));
        activity?.SetTag("tenant.id", req.TenantId);
        activity?.SetTag("aggregate.id", req.AggregateId);
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            var result = await ExecuteAsync(conn, req, Telemetry.TraceparentOf(activity), ct);
            await tx.CommitAsync(ct);
            return result;
        }
        catch (Exception e)
        {
            await tx.RollbackAsync(CancellationToken.None);
            activity?.SetStatus(ActivityStatusCode.Error, e.Message);
            throw;
        }
    }

    private async Task<Result> ExecuteAsync(NpgsqlConnection conn, Request req, string? traceparent, CancellationToken ct)
    {
        if (req.IdempotencyKey is { } key)
        {
            // 3.8.0 PD-02: the body's fingerprint goes in a row of its own (<key>#body); the response keeps its shape.
            var body = BodyFingerprint(req.Payload);
            var claimed = await Exec(conn, $"INSERT INTO {_s}.ghk_idempotency (tenant_id, key, status) VALUES ($1, $2, 'PROCESSING') ON CONFLICT DO NOTHING", ct, req.TenantId, key);
            if (claimed == 0)
            {
                await using (var seen = new NpgsqlCommand($"SELECT status, response FROM {_s}.ghk_idempotency WHERE tenant_id = $1 AND key = $2", conn) { Parameters = { new() { Value = req.TenantId }, new() { Value = key + "#body" } } })
                {
                    if (await seen.ExecuteScalarAsync(ct) is string seenBody && seenBody != body) return new Result("key-reused", req.AggregateId);
                }
                await using var read = new NpgsqlCommand($"SELECT status, response FROM {_s}.ghk_idempotency WHERE tenant_id = $1 AND key = $2", conn) { Parameters = { new() { Value = req.TenantId }, new() { Value = key } } };
                await using var reader = await read.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct) && reader.GetString(0) == "COMPLETED")
                {
                    var stored = JsonSerializer.Deserialize<Result>(reader.GetString(1))!;
                    return stored with { Status = "replayed" };
                }
                return new Result("in-progress", req.AggregateId);
            }
            await Exec(conn, $"INSERT INTO {_s}.ghk_idempotency (tenant_id, key, status) VALUES ($1, $2, $3)", ct, req.TenantId, key + "#body", body);
        }

        if (!Aggregates.TryGetValue(req.Type, out var apply)) throw new DomainValidationException($"Unknown aggregate type {req.Type}");
        string? state = null;
        long version = 0;
        var dataJson = "{}";
        string? ownerId = null;
        await using (var load = new NpgsqlCommand($"SELECT state, version, data, owner_id FROM {_s}.ghk_aggregates WHERE tenant_id = $1 AND aggregate_type = $2 AND id = $3 FOR UPDATE", conn)
        { Parameters = { new() { Value = req.TenantId }, new() { Value = req.Type }, new() { Value = req.AggregateId } } })
        await using (var reader = await load.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                state = reader.GetString(0);
                version = reader.GetInt32(1);
                dataJson = reader.GetString(2);
                ownerId = reader.IsDBNull(3) ? null : reader.GetString(3);
            }
        }
        // BOLA: another owner's aggregate does not exist for this caller (404, not 403: its existence is not revealed).
        var scope = Contracts.ScopeOf(req.Type, req.Caller);
        if (state is not null && !scope.Any && (scope.Subject is null || scope.Subject != ownerId)) throw new NotFoundException($"{req.Type} {req.AggregateId} was not found");
        if (state is null && !scope.Any && scope.Subject is null) throw new ForbiddenException($"{req.Type} needs a token with a subject (sub) to own what it creates");
        // Secrets (a password, a reset token) are validated, never stored: not in the read model, not in the event.
        var kept = (req.Payload ?? new Dictionary<string, object?>()).Where(kv => !Contracts.Secret.IsMatch(kv.Key) && !Contracts.IsSensitive(req.Type, kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var applied = apply(req.AggregateId, state, version, req.Command, kept);
        // The read model: the fields the commands wrote, the last value of each.
        var data = ParseData(dataJson);
        foreach (var (k, v) in kept) data[k] = Contracts.ToElement(v);
        // The owner is set once, when the aggregate is created: the caller, or the payload's owner field when a bypass
        // role (a teller) creates it for a customer. Its field in the read model always names it.
        var ownerField = Contracts.All.TryGetValue(req.Type, out var ownerOf) ? ownerOf.Owner : null;
        var owner = ownerId;
        if (state is null && ownerField is not null)
        {
            var given = kept.TryGetValue(ownerField, out var g) && g is not null ? Contracts.ToElement(g).ToString() : null;
            owner = !scope.Any ? scope.Subject : !string.IsNullOrEmpty(given) ? given : req.Caller?.Subject;
        }
        if (ownerField is not null && owner is not null) data[ownerField] = Contracts.ToElement(owner);

        await Exec(conn, $"INSERT INTO {_s}.ghk_aggregates (tenant_id, aggregate_type, id, state, version, data, deleted, owner_id) VALUES ($1, $2, $3, $4, $5, $6, $7, $8) " +
            "ON CONFLICT (tenant_id, aggregate_type, id) DO UPDATE SET state = EXCLUDED.state, version = EXCLUDED.version, data = EXCLUDED.data, deleted = EXCLUDED.deleted, updated_at = now()",
            ct, req.TenantId, req.Type, req.AggregateId, applied.State, (int)applied.Version, JsonSerializer.Serialize(data), Contracts.Command(req.Type, req.Command)?.Deletes == true, owner);
        // A command of a role aggregate (AssignDocente) gives its role to the user it names, or to the caller.
        if (Contracts.All.TryGetValue(req.Type, out var grantsOf) && grantsOf.Grants.TryGetValue(req.Command, out var role))
        {
            var user = kept.TryGetValue("user_id", out var uid) && uid is not null ? Contracts.ToElement(uid).ToString() : req.Caller?.Subject;
            if (!string.IsNullOrEmpty(user)) await Exec(conn, "UPDATE __SCHEMA__.ghk_aggregates SET data = jsonb_set(data::jsonb, '{roles}', (SELECT COALESCE(jsonb_agg(DISTINCT r), '[]'::jsonb) FROM jsonb_array_elements_text(COALESCE(data::jsonb -> 'roles', '[]'::jsonb) || jsonb_build_array($3::text)) AS r))::text, version = version + 1, updated_at = now() WHERE tenant_id = $1 AND aggregate_type = 'User' AND NOT deleted AND (id = $2 OR data::jsonb ->> 'legacy_id' = $2)".Replace("__SCHEMA__", _s), ct, req.TenantId, user, role);
        }
        await Exec(conn, $"INSERT INTO {_s}.ghk_outbox (id, tenant_id, aggregate_id, event_type, payload, traceparent) VALUES ($1, $2, $3, $4, $5, $6)",
            ct, Guid.NewGuid().ToString(), req.TenantId, req.AggregateId, applied.EventType, JsonSerializer.Serialize(applied.Event, applied.Event.GetType()), (object?)traceparent ?? DBNull.Value);
        var result = new Result("created", req.AggregateId, applied.EventType, applied.EventVersion);
        if (req.IdempotencyKey is { } completedKey)
        {
            await Exec(conn, $"UPDATE {_s}.ghk_idempotency SET status = 'COMPLETED', response = $3 WHERE tenant_id = $1 AND key = $2", ct, req.TenantId, completedKey, JsonSerializer.Serialize(result));
        }
        return result;
    }

    /// <summary>The aggregate as the tenant sees it (null for other tenants' aggregates).</summary>
    public async Task<Snapshot?> LoadAsync(string tenantId, string aggregateId, string aggregateType = DefaultAggregate)
    {
        await using var cmd = _db.CreateCommand($"SELECT state, version FROM {_s}.ghk_aggregates WHERE tenant_id = $1 AND aggregate_type = $2 AND id = $3");
        cmd.Parameters.Add(new() { Value = tenantId });
        cmd.Parameters.Add(new() { Value = aggregateType });
        cmd.Parameters.Add(new() { Value = aggregateId });
        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? new Snapshot(reader.GetString(0), reader.GetInt32(1)) : null;
    }

    internal static Dictionary<string, JsonElement> ParseData(string? json)
    {
        try
        {
            return string.IsNullOrWhiteSpace(json) ? new() : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json) ?? new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    /// <summary>An aggregate as the reads return it: the fields its commands wrote (none starting with _), id, state and version.</summary>
    private static Dictionary<string, object?> Item(string type, string id, string state, int version, string data)
    {
        var item = ParseData(data).Where(kv => !kv.Key.StartsWith('_')).ToDictionary(kv => kv.Key, kv => Contracts.Masked(type, kv.Key, kv.Value));
        item["id"] = id;
        item["state"] = state;
        item["version"] = version;
        return item;
    }

    /// <summary>
    /// The tenant's aggregates of a type that no command deleted, newest first. Filters keep those whose field equals
    /// the value (?editorial_id=7: the ListXByEditorial reads of the features).
    /// </summary>
    public async Task<ListResult> ListAsync(string tenantId, string aggregateType, IReadOnlyDictionary<string, string>? filters = null, int page = 1, int size = 20, Caller? caller = null)
    {
        if (caller is not null && Contracts.All.TryGetValue(aggregateType, out var contract)) Contracts.Authorize(contract.List, caller, $"{aggregateType}.list");
        return await ItemsAsync(tenantId, aggregateType, filters, page, size, caller);
    }

    /// <summary>
    /// A named query of the features (3.8.0 PD-05), GET &lt;route&gt;/queries/&lt;name&gt;: the list with the query's own roles.
    /// A By&lt;Field&gt; query requires that filter (422). An unknown name is not found.
    /// </summary>
    public async Task<ListResult> QueryAsync(string tenantId, string aggregateType, string name, IReadOnlyDictionary<string, string>? filters = null, int page = 1, int size = 20, Caller? caller = null)
    {
        var key = name.Replace('-', '_');
        if (!Contracts.All.TryGetValue(aggregateType, out var contract) || !contract.Queries.TryGetValue(key, out var query)) throw new NotFoundException($"{aggregateType} has no query {name}");
        Contracts.Authorize(query.Operation, caller, $"{aggregateType}.{key}");
        if (query.By is { } by && (filters is null || !filters.TryGetValue(by, out var value) || string.IsNullOrEmpty(value)))
            throw new DomainValidationException($"{by} is required") { Errors = [new FieldError(by, "required", $"{by} is required")] };
        return await ItemsAsync(tenantId, aggregateType, filters, page, size, caller);
    }

    /// <summary>Every live aggregate of a type, in every tenant: what a scheduled command runs on (Scheduler).</summary>
    public async Task<IReadOnlyList<(string TenantId, string Id)>> ScheduledTargetsAsync(string aggregateType)
    {
        await using var conn = await _db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand($"SELECT tenant_id, id FROM {_s}.ghk_aggregates WHERE aggregate_type = $1 AND NOT deleted ORDER BY tenant_id, id", conn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = aggregateType });
        var targets = new List<(string, string)>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) targets.Add((reader.GetString(0), reader.GetString(1)));
        return targets;
    }

    private async Task<ListResult> ItemsAsync(string tenantId, string aggregateType, IReadOnlyDictionary<string, string>? filters, int page, int size, Caller? caller)
    {
        var p = Math.Max(1, page);
        var n = Math.Clamp(size, 1, 200);
        var where = new List<string> { "tenant_id = $1", "aggregate_type = $2", "NOT deleted" };
        var args = new List<object> { tenantId, aggregateType };
        // BOLA: a caller limited to its own aggregates lists only those.
        var scope = Contracts.ScopeOf(aggregateType, caller);
        if (!scope.Any && scope.Subject is null) return new ListResult([], p, n, 0);
        if (!scope.Any)
        {
            args.Add(scope.Subject!);
            where.Add($"owner_id = ${args.Count}");
        }
        foreach (var (k, v) in filters ?? new Dictionary<string, string>())
        {
            if (!FieldName.IsMatch(k) || k.StartsWith('_')) continue;
            args.Add(k);
            args.Add(v);
            where.Add($"(data::jsonb ->> ${args.Count - 1}) = ${args.Count}");
        }
        var from = $"FROM {_s}.ghk_aggregates WHERE {string.Join(" AND ", where)}";
        await using var conn = await _db.OpenConnectionAsync();
        long total;
        await using (var count = new NpgsqlCommand($"SELECT count(*) {from}", conn))
        {
            foreach (var a in args) count.Parameters.Add(new NpgsqlParameter { Value = a });
            total = (long)(await count.ExecuteScalarAsync())!;
        }
        var items = new List<Dictionary<string, object?>>();
        await using (var select = new NpgsqlCommand($"SELECT id, state, version, data {from} ORDER BY updated_at DESC, id LIMIT {n} OFFSET {(p - 1) * n}", conn))
        {
            foreach (var a in args) select.Parameters.Add(new NpgsqlParameter { Value = a });
            await using var reader = await select.ExecuteReaderAsync();
            while (await reader.ReadAsync()) items.Add(Item(aggregateType, reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3)));
        }
        return new ListResult(items, p, n, total);
    }

    /// <summary>One aggregate of the tenant (null when it does not exist, belongs to another tenant or was deleted).</summary>
    public async Task<Dictionary<string, object?>?> GetAsync(string tenantId, string aggregateType, string aggregateId, Caller? caller = null)
    {
        if (caller is not null && Contracts.All.TryGetValue(aggregateType, out var contract)) Contracts.Authorize(contract.Get, caller, $"{aggregateType}.get");
        // BOLA: another owner's aggregate is not found.
        var scope = Contracts.ScopeOf(aggregateType, caller);
        if (!scope.Any && scope.Subject is null) return null;
        await using var cmd = _db.CreateCommand($"SELECT id, state, version, data FROM {_s}.ghk_aggregates WHERE tenant_id = $1 AND aggregate_type = $2 AND id = $3 AND NOT deleted" + (scope.Any ? "" : " AND owner_id = $4"));
        cmd.Parameters.Add(new() { Value = tenantId });
        cmd.Parameters.Add(new() { Value = aggregateType });
        cmd.Parameters.Add(new() { Value = aggregateId });
        if (!scope.Any) cmd.Parameters.Add(new() { Value = scope.Subject! });
        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Item(aggregateType, reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3)) : null;
    }

    internal static async Task<int> Exec(NpgsqlConnection conn, string sql, CancellationToken ct, params object?[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.Add(new NpgsqlParameter { Value = arg ?? DBNull.Value });
        return await cmd.ExecuteNonQueryAsync(ct);
    }
}
