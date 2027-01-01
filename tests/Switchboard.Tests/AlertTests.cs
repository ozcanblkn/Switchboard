using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Switchboard.Alerts;
using Switchboard.Channels;

namespace Switchboard.Tests;

public class AlertTests
{
    private static readonly DateTimeOffset Monday9 = new(2027, 1, 4, 9, 0, 0, TimeSpan.Zero);

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(Status);
        }
    }

    private static (AlertMonitor Monitor, CaptureHandler Hook) Monitor(TestEngine t, ManualTime time, params AlertRule[] rules)
    {
        var hook = new CaptureHandler();
        var monitor = new AlertMonitor(t.Engine, new HttpClient(hook), NullLogger<AlertMonitor>.Instance, time);
        monitor.Load(rules);
        return (monitor, hook);
    }

    private static AlertRule Rule(AlertCondition condition, Func<AlertRule, AlertRule>? configure = null)
    {
        var rule = new AlertRule { Id = "r1", Name = "On call", Condition = condition, Actions = [new WebhookAction("https://hooks.test/alert")] };
        return configure is null ? rule : configure(rule);
    }

    private static ChannelDefinition Failing(string id) => Samples.Channel(id, destinations: Samples.Capture()) with
    {
        Transformer = [new ScriptStep { Code = "throw new Error('bad ward');" }],
    };

    [Fact]
    public async Task Errors_are_counted_and_throttled_per_channel()
    {
        var time = new ManualTime(Monday9);
        await using var t = await TestEngine.CreateAsync(time: time);
        await t.DeployAsync(Failing("lab"));
        var (monitor, hook) = Monitor(t, time, Rule(AlertCondition.Error, r => r with { ThrottleMinutes = 10 }));
        await monitor.EvaluateAsync(CancellationToken.None); // sets the starting point

        time.Advance(TimeSpan.FromSeconds(1));
        await t.SendAsync("lab", Samples.Adt("1"));
        await t.SendAsync("lab", Samples.Adt("2"));
        time.Advance(TimeSpan.FromSeconds(30));
        await monitor.EvaluateAsync(CancellationToken.None);

        var first = JsonSerializer.Deserialize<JsonElement>(Assert.Single(hook.Bodies));
        Assert.Equal("lab: 2 errors", first.GetProperty("subject").GetString());
        Assert.Contains("bad ward", first.GetProperty("text").GetString());

        // within the throttle window: counted, not sent
        await t.SendAsync("lab", Samples.Adt("3"));
        time.Advance(TimeSpan.FromMinutes(5));
        await monitor.EvaluateAsync(CancellationToken.None);
        Assert.Single(hook.Bodies);

        time.Advance(TimeSpan.FromMinutes(6));
        await monitor.EvaluateAsync(CancellationToken.None);
        Assert.Equal(2, hook.Bodies.Count);
        Assert.Contains("lab: 1 error", hook.Bodies[1]);
        Assert.Equal(2, monitor.History.Count);
    }

    [Fact]
    public async Task Queue_depth_alerts_once_and_reports_when_the_queue_drains()
    {
        var time = new ManualTime(Monday9);
        await using var t = await TestEngine.CreateAsync(time: time);
        var port = TestEngine.FreePort();
        await t.DeployAsync(Samples.Channel("adt", destinations: new MllpDestination { Name = "emr", Host = "127.0.0.1", Port = port, TimeoutSeconds = 1 }));
        var (monitor, hook) = Monitor(t, time, Rule(AlertCondition.QueueDepth, r => r with { Threshold = 2 }));

        await t.SendAsync("adt", Samples.Adt("1"));
        await monitor.EvaluateAsync(CancellationToken.None);
        Assert.Empty(hook.Bodies);

        await t.SendAsync("adt", Samples.Adt("2"));
        await monitor.EvaluateAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromMinutes(1));
        await monitor.EvaluateAsync(CancellationToken.None);
        Assert.Contains("adt / emr: 2 queued", Assert.Single(hook.Bodies));

        await t.Store.ClearQueueAsync("adt", "emr", "test", CancellationToken.None);
        await monitor.EvaluateAsync(CancellationToken.None);
        Assert.Equal(2, hook.Bodies.Count);
        var resolved = JsonSerializer.Deserialize<JsonElement>(hook.Bodies[1]);
        Assert.True(resolved.GetProperty("resolved").GetBoolean());
        Assert.Equal("emr", resolved.GetProperty("destination").GetString());
    }

    [Fact]
    public async Task Inactivity_only_alerts_inside_active_hours()
    {
        var time = new ManualTime(Monday9);
        await using var t = await TestEngine.CreateAsync(time: time);
        await t.DeployAsync(Samples.Channel("adt", destinations: Samples.Capture()));
        var (monitor, hook) = Monitor(t, time, Rule(AlertCondition.Inactivity, r => r with { Minutes = 30, ActiveHours = "07:00-19:00", ActiveDays = ["mon", "tue", "wed", "thu", "fri"] }));

        time.Advance(TimeSpan.FromMinutes(20));
        await monitor.EvaluateAsync(CancellationToken.None);
        Assert.Empty(hook.Bodies);

        time.Advance(TimeSpan.FromMinutes(15));
        await monitor.EvaluateAsync(CancellationToken.None);
        Assert.Contains("adt: no messages for 35 min", Assert.Single(hook.Bodies));

        await t.SendAsync("adt", Samples.Adt());
        await monitor.EvaluateAsync(CancellationToken.None);
        Assert.Contains("Resolved: adt: receiving again", hook.Bodies[1]);

        // quiet overnight is expected
        time.Advance(TimeSpan.FromHours(12)); // 21:35
        await monitor.EvaluateAsync(CancellationToken.None);
        Assert.Equal(2, hook.Bodies.Count);
    }

    [Fact]
    public async Task Rules_only_watch_their_channels_and_tags()
    {
        var time = new ManualTime(Monday9);
        await using var t = await TestEngine.CreateAsync(time: time);
        await t.DeployAsync(Failing("lab") with { Tags = ["lab"] });
        await t.DeployAsync(Failing("adt"));
        var (monitor, hook) = Monitor(t, time, Rule(AlertCondition.Error, r => r with { Channels = ["tag:lab"] }));
        await monitor.EvaluateAsync(CancellationToken.None);

        await t.SendAsync("lab", Samples.Adt("1"));
        await t.SendAsync("adt", Samples.Adt("2"));
        time.Advance(TimeSpan.FromSeconds(30));
        await monitor.EvaluateAsync(CancellationToken.None);

        Assert.Contains("\"channelId\":\"lab\"", Assert.Single(hook.Bodies));
    }

    [Fact]
    public async Task A_failing_action_is_recorded_and_the_others_still_run()
    {
        var time = new ManualTime(Monday9);
        await using var t = await TestEngine.CreateAsync(time: time);
        await t.DeployAsync(Samples.Channel("alerts-in", new ChannelSource(), Samples.Capture()));
        var rule = Rule(AlertCondition.Error) with { Actions = [new WebhookAction("https://hooks.test/a"), new ChannelAction("alerts-in")] };
        var (monitor, hook) = Monitor(t, time, rule);
        hook.Status = HttpStatusCode.BadGateway;

        var entry = await monitor.TestAsync(rule, CancellationToken.None);

        Assert.False(entry.Deliveries[0].Ok);
        Assert.Equal("HTTP 502", entry.Deliveries[0].Error);
        Assert.True(entry.Deliveries[1].Ok);
        var routed = await t.Store.SearchAsync(new Storage.MessageQuery { ChannelId = "alerts-in" }, CancellationToken.None);
        Assert.Contains("Test alert", (await t.Store.GetAsync(Assert.Single(routed.Items).Id, CancellationToken.None))!.Raw);
    }

    [Fact]
    public void Alert_files_are_validated()
    {
        var file = AlertJson.Deserialize("""
            { "alerts": [
              { "id": "Bad Id", "condition": "queueDepth", "threshold": 0, "actions": [] },
              { "id": "mail", "condition": "error", "activeHours": "7-19", "channels": ["nope"], "actions": [ { "type": "email", "to": "a@b.test" } ] },
              { "id": "hook", "condition": "inactivity", "activeDays": ["someday"], "actions": [ { "type": "webhook", "url": "ftp://x" } ] }
            ] }
            """);

        var errors = AlertJson.Validate(file, ["adt"], smtpConfigured: false);

        Assert.Contains(errors, e => e.Contains("alerts[0].id"));
        Assert.Contains(errors, e => e.Contains("threshold must be at least 1"));
        Assert.Contains(errors, e => e.Contains("add at least one action"));
        Assert.Contains(errors, e => e.Contains("activeHours '7-19'"));
        Assert.Contains(errors, e => e.Contains("no channel 'nope'"));
        Assert.Contains(errors, e => e.Contains("Switchboard:Smtp:Host"));
        Assert.Contains(errors, e => e.Contains("'someday' is not a day"));
        Assert.Contains(errors, e => e.Contains("http(s) URL"));
    }
}
