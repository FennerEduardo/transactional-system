using System.Diagnostics;
using System.Text;
using transactionalsystem.Domain.Kernel;
using transactionalsystem.Runtime;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Xunit;

namespace transactionalsystem.Tests.Runtime;

/// <summary>
/// Runtime integration tests (docs/RUNTIME-KERNEL.md, IT1-IT7). Requires DATABASE_URL and the selected broker
/// (GHK_BROKER: rabbitmq with AMQP_URL, pubsub with PUBSUB_PROJECT_ID [+ PUBSUB_EMULATOR_HOST], servicebus).
/// </summary>
[Trait("Category", "Integration")]
[Collection("runtime")]
public sealed class RuntimeIntegrationTests : IAsyncLifetime
{
    private const string Command = "process_transactional_system";
    private const string Event = "TransactionalSystemProcessed";
    /// <summary>A payload that passes the command's rules (from the feature's fields).</summary>
    private static readonly Dictionary<string, object?> Payload = new();
    private static readonly string[] Required = [];
    private static readonly string[] Roles = [];
    private readonly NpgsqlDataSource _db;
    private readonly string _schema;
    private readonly string _uid;
    private IBroker _broker = null!;
    private Topology _topology = null!;

    public RuntimeIntegrationTests()
    {
        var dbUrl = Environment.GetEnvironmentVariable("DATABASE_URL");
        if (string.IsNullOrEmpty(dbUrl) || !Brokers.Configured())
            throw new InvalidOperationException("Integration tests need DATABASE_URL and the broker variables (see docs/RUNTIME-KERNEL.md).");
        _db = Connections.FromUrl(dbUrl);
        _uid = Guid.NewGuid().ToString("N")[..12];
        _schema = $"it_{_uid}";
    }

    public async Task InitializeAsync()
    {
        await Schema.MigrateAsync(_db, _schema);
        _broker = await Brokers.ConnectAsync();
        // Brokers with fixed entities (Service Bus emulator) share one topology, emptied before each test.
        _topology = _broker.DynamicTopology ? Topology.ForPrefix($"it-{_uid}") : Topology.ForPrefix("it");
        await _broker.DeclareAsync(_topology);
        if (!_broker.DynamicTopology)
        {
            await Receive(_topology.Queue, 0);
            await Receive(_topology.Dlq, 0);
        }
    }

    public async Task DisposeAsync()
    {
        await using (var cmd = _db.CreateCommand($"DROP SCHEMA IF EXISTS {_schema} CASCADE")) await cmd.ExecuteNonQueryAsync();
        await _broker.DisposeAsync();
        await _db.DisposeAsync();
    }

    /// <summary>Receives and acknowledges messages until the expected number arrived and the source stays quiet for 500 ms (10 s at most).</summary>
    private async Task<List<BrokerMessage>> Receive(string source, int expected)
    {
        var received = new List<BrokerMessage>();
        await using var subscription = await _broker.SubscribeAsync(source, _topology);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        var quietSince = DateTime.UtcNow;
        while (DateTime.UtcNow < deadline && (received.Count < expected || DateTime.UtcNow - quietSince < TimeSpan.FromMilliseconds(500)))
        {
            var delivery = await subscription.PollAsync();
            if (delivery is null)
            {
                await Task.Delay(50);
                continue;
            }
            received.Add(delivery.Message);
            await delivery.Ack();
            quietSince = DateTime.UtcNow;
        }
        return received;
    }

    private async Task<long> Count(string table, string where = "true", params object[] args)
    {
        await using var cmd = _db.CreateCommand($"SELECT count(*) FROM {_schema}.{table} WHERE {where}");
        foreach (var a in args) cmd.Parameters.Add(new NpgsqlParameter { Value = a });
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task IT1_AtomicWriteAndRollback()
    {
        var service = new CommandService(_db, _schema);
        var result = await service.HandleAsync(new("t1", "agg-1", Command, Payload));
        Assert.Equal(("created", Event, 1L), (result.Status, result.EventType, result.Version!.Value));
        Assert.Equal(1, (await service.LoadAsync("t1", "agg-1"))!.Version);
        Assert.Equal(1, await Count("ghk_outbox", "aggregate_id = $1", "agg-1"));

        var failure = await Assert.ThrowsAsync<NotFoundException>(() => service.HandleAsync(new("t1", "agg-2", "no_such_command", IdempotencyKey: "k-fail")));
        Assert.Contains("Unknown command", failure.Message);
        Assert.Null(await service.LoadAsync("t1", "agg-2"));
        Assert.Equal(0, await Count("ghk_outbox", "aggregate_id = $1", "agg-2"));
        Assert.Equal(0, await Count("ghk_idempotency", "key = $1", "k-fail"));
    }

    [Fact]
    public async Task IT2_ConcurrentIdempotentRequests()
    {
        var service = new CommandService(_db, _schema);
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => service.HandleAsync(new("t1", "agg-1", Command, Payload, IdempotencyKey: "key-1")))));
        Assert.Equal(1, await Count("ghk_outbox"));
        Assert.Equal(1, (await service.LoadAsync("t1", "agg-1"))!.Version);
        Assert.Single(results, r => r.Status == "created");
        Assert.All(results, r => Assert.Equal((Event, 1L), (r.EventType, r.Version!.Value)));
    }

    [Fact]
    public async Task IT2b_SameKeyWithAnotherBodyIsRefused()
    {
        var service = new CommandService(_db, _schema);
        var other = new Dictionary<string, object?>(Payload) { ["ghk_probe"] = "another body" };
        await service.HandleAsync(new("t1", "agg-r", Command, Payload, IdempotencyKey: "key-r"));
        Assert.Equal("replayed", (await service.HandleAsync(new("t1", "agg-r", Command, new Dictionary<string, object?>(Payload), IdempotencyKey: "key-r"))).Status);
        Assert.Equal("key-reused", (await service.HandleAsync(new("t1", "agg-r", Command, other, IdempotencyKey: "key-r"))).Status);
        Assert.Equal(1, await Count("ghk_outbox", "aggregate_id = $1", "agg-r"));
    }

    [Fact]
    public async Task IT3_ConcurrentRelaysPublishExactlyOnce()
    {
        var service = new CommandService(_db, _schema);
        for (var i = 0; i < 20; i++) await service.HandleAsync(new("t1", $"agg-{i}", Command, Payload));
        async Task<int> Drain(string worker)
        {
            await using var publisher = await _broker.PublisherAsync(_topology.Exchange);
            var relay = new OutboxRelay(_db, publisher, _schema);
            var total = 0;
            for (var n = await relay.PublishBatchAsync(worker, 3); n > 0; n = await relay.PublishBatchAsync(worker, 3)) total += n;
            return total;
        }
        var totals = await Task.WhenAll(Task.Run(() => Drain("relay-a")), Task.Run(() => Drain("relay-b")));
        Assert.Equal(20, totals.Sum());
        Assert.Equal(0, await Count("ghk_outbox", "published_at IS NULL"));
        var received = await Receive(_topology.Queue, 20);
        Assert.Equal(20, received.Count);
        Assert.Equal(20, received.Select(m => m.MessageId).Distinct().Count());
    }

    [Fact]
    public async Task IT8_ReadsReturnWhatCommandsWrote_FieldsAndRolesAreEnforced()
    {
        var service = new CommandService(_db, _schema);
        await service.HandleAsync(new("t1", "read-1", Command, Payload));
        var item = await service.GetAsync("t1", "TransactionalSystem", "read-1");
        Assert.NotNull(item);
        Assert.Equal("read-1", item!["id"]);
        // What the reads return: no secret nor sensitive field, the masked ones masked (K-07).
        var visible = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>("{}")!;
        foreach (var (k, v) in visible) Assert.Equal(v.GetRawText(), System.Text.Json.JsonSerializer.Serialize(item[k]));
        foreach (var k in Payload.Keys) if (!visible.ContainsKey(k) && k is not ("id" or "state" or "version")) Assert.False(item.ContainsKey(k), k);
        Assert.Contains((await service.ListAsync("t1", "TransactionalSystem")).Items, i => (string)i["id"]! == "read-1");
        Assert.Equal(0, (await service.ListAsync("t2", "TransactionalSystem")).Total);
        Assert.Null(await service.GetAsync("t2", "TransactionalSystem", "read-1"));
        if (Required.Length > 0)
        {
            var invalid = await Assert.ThrowsAsync<DomainValidationException>(() => service.HandleAsync(new("t1", "read-2", Command, new Dictionary<string, object?>())));
            Assert.Contains($"{Required[0]} is required", invalid.Message);
            Assert.Null(await service.LoadAsync("t1", "read-2"));
        }
        if (Roles.Length > 0)
        {
            await Assert.ThrowsAsync<ForbiddenException>(() => service.HandleAsync(new("t1", "read-3", Command, Payload, Caller: new Caller(null, [], []))));
            await service.HandleAsync(new("t1", "read-3", Command, Payload, Caller: new Caller("u1", [Roles[0]], [])));
        }
    }

    [Fact]
    public async Task IT4_TenantIsolation()
    {
        var service = new CommandService(_db, _schema);
        await service.HandleAsync(new("tenant-a", "shared-id", Command, Payload));
        Assert.Null(await service.LoadAsync("tenant-b", "shared-id"));
        await service.HandleAsync(new("tenant-b", "shared-id", Command, Payload));
        Assert.Equal(1, (await service.LoadAsync("tenant-a", "shared-id"))!.Version);
        Assert.Equal(1, (await service.LoadAsync("tenant-b", "shared-id"))!.Version);
        Assert.Equal(1, await Count("ghk_outbox", "tenant_id = $1", "tenant-a"));
    }

    [Fact]
    public async Task IT5_SagaCompensatesInReverseOrder()
    {
        var saga = new SagaOrchestrator(_db, _schema);
        var log = new List<string>();
        SagaOrchestrator.Step Step(string name, bool fail = false) => new(name,
            () => { if (fail) throw new InvalidOperationException($"{name} failed"); log.Add($"do:{name}"); return Task.CompletedTask; },
            () => { log.Add($"undo:{name}"); return Task.CompletedTask; });
        Assert.Equal("COMPENSATED", await saga.RunAsync("saga-1", "t1", new[] { Step("reserve"), Step("charge"), Step("ship", fail: true) }));
        Assert.Equal(new[] { "do:reserve", "do:charge", "undo:charge", "undo:reserve" }, log);
        var status = await saga.StatusAsync("saga-1");
        Assert.Equal("COMPENSATED", status!.Value);
        Assert.Empty(status.CompletedSteps);
        Assert.Equal("COMPLETED", await saga.RunAsync("saga-2", "t1", new[] { Step("reserve"), Step("charge") }));
    }

    [Fact]
    public async Task IT6_InboxDeduplicatesAndDeadLetters()
    {
        var handled = new List<string>();
        await using (var publisher = await _broker.PublisherAsync(_topology.Exchange))
        await using (var subscription = await _broker.SubscribeAsync(_topology.Queue, _topology))
        {
            var consumer = new InboxConsumer(_db, subscription, "it-consumer", (json, meta) =>
            {
                if (json.TryGetProperty("poison", out _)) throw new InvalidOperationException("cannot process");
                handled.Add(meta.MessageId);
                return Task.CompletedTask;
            }, _schema);
            foreach (var (id, body) in new[] { ("m-1", "{\"ok\": true}"), ("m-1", "{\"ok\": true}"), ("m-poison", "{\"poison\": true}") })
                await publisher.PublishAsync(new BrokerMessage(id, "Test", "t1", null, Encoding.UTF8.GetBytes(body)));
            await consumer.DrainAsync(TimeSpan.FromSeconds(1));
        }
        Assert.Equal(new[] { "m-1" }, handled);
        Assert.Equal(1, await Count("ghk_inbox", "consumer = $1", "it-consumer"));
        Assert.Equal(new[] { "m-poison" }, (await Receive(_topology.Dlq, 1)).Select(m => m.MessageId));
    }

    [Fact]
    public async Task Records_the_RED_metrics_of_the_commands()
    {
        var outcomes = new System.Collections.Concurrent.ConcurrentBag<string>();
        var durations = 0;
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) => { if (instrument.Meter.Name == "ghk.runtime") l.EnableMeasurementEvents(instrument); };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            if (instrument.Name != "ghk.commands") return;
            var tenantTags = tags.ToArray();
            if (tenantTags.FirstOrDefault(t => t.Key == "outcome").Value is string o) outcomes.Add(o);
        });
        listener.SetMeasurementEventCallback<double>((instrument, _, _, _) => { if (instrument.Name == "ghk.command.duration" && instrument.Unit == "s") Interlocked.Increment(ref durations); });
        listener.Start();
        var service = new CommandService(_db, _schema);
        await service.HandleAsync(new("metrics", $"m-{Guid.NewGuid()}", Command, Payload));
        await Assert.ThrowsAnyAsync<Exception>(() => service.HandleAsync(new("metrics", $"m-{Guid.NewGuid()}", "no_such_command")));
        Assert.Contains("created", outcomes);
        Assert.Contains("not_found", outcomes);
        Assert.True(durations >= 2);
    }

    [Fact]
    public async Task IT7_TraceContextPropagation()
    {
        var exported = new List<Activity>();
        using var provider = Sdk.CreateTracerProviderBuilder().AddSource(Telemetry.Source.Name).AddInMemoryExporter(exported).Build();
        var service = new CommandService(_db, _schema);
        await service.HandleAsync(new("t1", "agg-1", Command, Payload, Traceparent: "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"));
        await using (var cmd = _db.CreateCommand($"SELECT traceparent FROM {_schema}.ghk_outbox"))
            Assert.Contains("4bf92f3577b34da6a3ce929d0e0e4736", (string)(await cmd.ExecuteScalarAsync())!);
        await using (var publisher = await _broker.PublisherAsync(_topology.Exchange))
            Assert.Equal(1, await new OutboxRelay(_db, publisher, _schema).PublishBatchAsync("relay", 10));
        var received = 0;
        await using (var subscription = await _broker.SubscribeAsync(_topology.Queue, _topology))
            await new InboxConsumer(_db, subscription, "trace-consumer", (_, _) => { received++; return Task.CompletedTask; }, _schema).DrainAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, received);
        provider!.ForceFlush();

        // Only this test's trace: the HTTP tests run in parallel and their commands report to the same source.
        var mine = exported.Where(a => a.TraceId.ToHexString() == "4bf92f3577b34da6a3ce929d0e0e4736").ToList();
        var command = mine.Single(a => a.Kind == ActivityKind.Internal);
        var producer = mine.Single(a => a.Kind == ActivityKind.Producer);
        var consumer = mine.Single(a => a.Kind == ActivityKind.Consumer);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", command.TraceId.ToHexString());
        Assert.Equal("00f067aa0ba902b7", command.ParentSpanId.ToHexString());
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", producer.TraceId.ToHexString());
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", consumer.TraceId.ToHexString());
        Assert.Equal(producer.SpanId, consumer.ParentSpanId);
    }
}
