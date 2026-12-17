using transactionalsystem.Domain.Kernel;
using transactionalsystem.Runtime;
using Xunit;

namespace transactionalsystem.Tests.Runtime;

public class SchedulerTests
{
    private static DateTimeOffset At(string iso) => DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void Evaluates_five_field_crons_in_UTC()
    {
        Assert.True(Scheduler.CronMatches("0 0 * * *", At("2026-03-02T00:00:00Z")));
        Assert.False(Scheduler.CronMatches("0 0 * * *", At("2026-03-02T00:01:00Z")));
        Assert.True(Scheduler.CronMatches("*/15 9-17 * * 1-5", At("2026-03-02T09:45:00Z")));
        Assert.False(Scheduler.CronMatches("*/15 9-17 * * 1-5", At("2026-03-01T09:45:00Z")));
        Assert.True(Scheduler.CronMatches("30 2 1 1,7 *", At("2026-07-01T02:30:00Z")));
        // Sunday is 0 or 7; day of month or day of week when both are set.
        Assert.True(Scheduler.CronMatches("0 12 * * 7", At("2026-03-01T12:00:00Z")));
        Assert.True(Scheduler.CronMatches("0 12 15 * 1", At("2026-03-02T12:00:00Z")));
        Assert.False(Scheduler.CronMatches("0 12 15 * 1", At("2026-03-03T12:00:00Z")));
    }

    private sealed class FakePort : Scheduler.IPort
    {
        public List<string> Calls { get; } = [];

        public Task<IReadOnlyList<(string TenantId, string Id)>> TargetsAsync(string aggregateType) =>
            Task.FromResult<IReadOnlyList<(string TenantId, string Id)>>([("t1", "a"), ("t2", "b")]);

        public Task RunAsync(string tenantId, string aggregateType, string aggregateId, string command, string idempotencyKey)
        {
            Calls.Add($"{tenantId}/{aggregateId}/{command}/{idempotencyKey}");
            if (aggregateId == "b") throw new DomainValidationException("not in that state");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Runs_the_command_on_every_live_aggregate_skipping_the_ones_the_domain_rejects()
    {
        var port = new FakePort();
        Assert.Equal((1, 1), await Scheduler.RunScheduledAsync(port, "Order", "expire_order", "cron-1"));
        Assert.Equal(new[] { "t1/a/expire_order/ghk-schedule:cron-1", "t2/b/expire_order/ghk-schedule:cron-1" }, port.Calls);
    }
}
