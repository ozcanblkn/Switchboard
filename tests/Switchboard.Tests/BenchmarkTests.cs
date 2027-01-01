using Switchboard.Bench;
using Switchboard.Hl7;

namespace Switchboard.Tests;

/// <summary>Runs the benchmark harness on a handful of messages so it keeps working as the engine changes.
/// These tests check that the harness measures what it claims to, not how fast anything is.</summary>
public class BenchmarkTests
{
    [Theory]
    [InlineData(Scenarios.Passthrough)]
    [InlineData(Scenarios.Transform)]
    [InlineData(Scenarios.TransformScript)]
    [InlineData(Scenarios.Queued)]
    public async Task Every_scenario_delivers_every_message(string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var options = new BenchOptions { Messages = 30, Connections = 3, Warmup = 5 };

        var r = await BenchmarkHarness.RunAsync(scenario, options, timeout.Token);

        Assert.Equal(0, r.Errors);
        Assert.Equal(30, r.Delivered);
        Assert.True(r.MessagesPerSecond > 0);
        var l = r.AckLatencyMs;
        Assert.True(l.P50 > 0 && l.P50 <= l.P95 && l.P95 <= l.P99 && l.P99 <= l.Max, $"percentiles out of order: {l}");
        Assert.Equal(scenario == Scenarios.Queued, r.DrainSeconds is not null);
    }

    [Fact]
    public void Percentiles_use_the_nearest_rank()
    {
        // 1..100 ms in shuffled order, at a 1000 ticks per second clock
        var ticks = Enumerable.Range(1, 100).Select(i => (long)i).OrderBy(i => (i * 37) % 101).ToArray();

        var s = LatencySummary.FromTicks(ticks, frequency: 1000);

        Assert.Equal(50_000, s.P50 * 1000, precision: 6);
        Assert.Equal(95_000, s.P95 * 1000, precision: 6);
        Assert.Equal(99_000, s.P99 * 1000, precision: 6);
        Assert.Equal(100_000, s.Max * 1000, precision: 6);
        Assert.Equal(50_500, s.Mean * 1000, precision: 6);
    }

    [Fact]
    public void Options_parse_and_reject_bad_values()
    {
        var o = BenchOptions.Parse(["--messages", "500", "--connections", "8", "--warmup", "0", "--scenario", "all", "--json"]);

        Assert.Equal(500, o.Messages);
        Assert.Equal(8, o.Connections);
        Assert.Equal(0, o.Warmup);
        Assert.Equal(Scenarios.All, o.Scenarios);
        Assert.True(o.Json);
        Assert.False(o.Help);
        Assert.True(BenchOptions.Parse(["--help"]).Help);
        Assert.Throws<ArgumentException>(() => BenchOptions.Parse(["--connections", "0"]));
        Assert.Throws<ArgumentException>(() => BenchOptions.Parse(["--scenario", "fastest"]));
        Assert.Throws<ArgumentException>(() => BenchOptions.Parse(["--messages"]));
        Assert.Throws<ArgumentException>(() => BenchOptions.Parse(["--verbose"]));
    }

    [Fact]
    public async Task The_harness_rejects_a_scenario_it_does_not_know()
    {
        // Scenarios.Build would otherwise deploy the transform channel and report it under the wrong name
        await Assert.ThrowsAsync<ArgumentException>(() =>
            BenchmarkHarness.RunAsync("fastest", new BenchOptions { Messages = 1, Warmup = 0 }, CancellationToken.None));
    }

    [Fact]
    public async Task Waiting_for_deliveries_stops_when_cancelled()
    {
        // The test run and Ctrl+C in the tool cancel the token; the wait must not hold on for the full drain timeout
        await using var receiver = new AckingReceiver();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var wait = receiver.WaitForAsync(1, TimeSpan.FromMinutes(5), cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void Synthetic_messages_are_valid_distinct_and_pass_the_benchmark_filter()
    {
        var messages = Enumerable.Range(0, 20).Select(i => Hl7Message.Parse(SyntheticAdt.Create(i))).ToList();

        Assert.Equal(20, messages.Select(m => m.ControlId).Distinct().Count());
        Assert.Equal(20, messages.Select(m => m.Get("PID-3.1")).Distinct().Count());
        Assert.All(messages, m =>
        {
            Assert.Equal("ADT", m.Get("MSH-9.1"));
            Assert.Contains(m.Get("MSH-9.2"), new[] { "A01", "A02", "A03", "A08" });
            Assert.Equal(7, m.Segments.Count);
        });
    }
}
