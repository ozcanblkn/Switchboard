using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Switchboard.Channels;
using Switchboard.Pipeline;
using Switchboard.Storage;
using Tags = Switchboard.Pipeline.SwitchboardTelemetry.Tags;

namespace Switchboard.Tests;

/// <summary>Records every finished Switchboard span. Listeners are process-wide and tests run in parallel, so
/// assertions select spans by trace id or by a channel id only one test uses.</summary>
public sealed class SpanCollector : IDisposable
{
    private readonly ActivityListener _listener;
    private readonly ConcurrentQueue<Activity> _spans = new();

    public SpanCollector()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == SwitchboardTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _spans.Enqueue,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public IReadOnlyList<Activity> Spans => [.. _spans];

    public IReadOnlyList<Activity> InTrace(ActivityTraceId trace) => [.. _spans.Where(s => s.TraceId == trace)];

    public Activity Receive(string channelId) =>
        Assert.Single(_spans, s => s.OperationName == $"receive {channelId}" && (string?)s.GetTagItem(Tags.ChannelId) == channelId);

    public void Dispose() => _listener.Dispose();
}

public sealed class TelemetryTests
{
    private static string Unique(string name) => $"{name}-{Guid.NewGuid().ToString("N")[..8]}";

    private static Activity Child(IEnumerable<Activity> spans, Activity parent, string name) =>
        Assert.Single(spans, s => s.ParentSpanId == parent.SpanId && s.OperationName == name);

    [Fact]
    public async Task A_message_gets_a_receive_span_with_children_for_each_stage_and_send()
    {
        using var spans = new SpanCollector();
        await using var t = await TestEngine.CreateAsync();
        var id = Unique("otel-basic");
        await t.DeployAsync(Samples.Channel(id, destinations: Samples.Capture("archive")));

        var result = await t.SendAsync(id, Samples.Adt(controlId: "CTRL-7"));

        var receive = spans.Receive(id);
        Assert.Equal(ActivityKind.Server, receive.Kind);
        Assert.Equal(result.MessageId, receive.GetTagItem(Tags.MessageId));
        Assert.Equal("hl7v2", receive.GetTagItem(Tags.DataType));
        Assert.Equal("ADT^A01", receive.GetTagItem(Tags.MessageType));
        Assert.Equal("CTRL-7", receive.GetTagItem(Tags.ControlId));
        Assert.Equal("sent", receive.GetTagItem(Tags.Status));
        Assert.Equal(ActivityStatusCode.Unset, receive.Status);

        var trace = spans.InTrace(receive.TraceId);
        var source = Child(trace, receive, "transform source");
        Assert.Equal(true, source.GetTagItem(Tags.FilterAccepted));
        var stage = Child(trace, receive, "transform archive");
        Assert.Equal("archive", stage.GetTagItem(Tags.Destination));
        var send = Child(trace, receive, "send archive");
        Assert.Equal(ActivityKind.Client, send.Kind);
        Assert.Equal("script", send.GetTagItem(Tags.ConnectorType));
        Assert.Equal(1, send.GetTagItem(Tags.Attempt));
        Assert.Equal("ok", send.GetTagItem(Tags.Outcome));
        Assert.Equal(false, send.GetTagItem(Tags.Queued));

        var stored = await t.Store.GetAsync(result.MessageId, CancellationToken.None);
        Assert.Equal(receive.TraceId.ToHexString(), stored!.SourceMap[SwitchboardTelemetry.TraceIdKey]);
        Assert.Equal(receive.SpanId.ToHexString(), stored.SourceMap[SwitchboardTelemetry.SpanIdKey]);
    }

    [Fact]
    public async Task Routing_to_another_channel_continues_the_same_trace()
    {
        using var spans = new SpanCollector();
        await using var t = await TestEngine.CreateAsync();
        var (upstream, viaDestination, viaScript) = (Unique("otel-up"), Unique("otel-down"), Unique("otel-lookup"));
        await t.DeployAsync(Samples.Channel(viaDestination, destinations: Samples.Capture()));
        await t.DeployAsync(Samples.Channel(viaScript, destinations: Samples.Capture()));
        await t.DeployAsync(Samples.Channel(upstream, destinations: new ChannelDestination { Name = "forward", ChannelId = viaDestination }) with
        {
            Transformer = [new ScriptStep { Code = $"router.routeMessage('{viaScript}', msg);" }],
        });

        await t.SendAsync(upstream, Samples.Adt());

        var root = spans.Receive(upstream);
        var trace = spans.InTrace(root.TraceId);
        var send = Child(trace, root, "send forward");
        var downstream = spans.Receive(viaDestination);
        Assert.Equal(root.TraceId, downstream.TraceId);
        Assert.Equal(send.SpanId, downstream.ParentSpanId);
        Assert.Equal("sent", downstream.GetTagItem(Tags.Status));

        var transform = Child(trace, root, "transform source");
        var routed = spans.Receive(viaScript);
        Assert.Equal(root.TraceId, routed.TraceId);
        Assert.Equal(transform.SpanId, routed.ParentSpanId);

        var page = await t.Store.SearchAsync(new MessageQuery { ChannelId = viaDestination }, CancellationToken.None);
        var stored = await t.Store.GetAsync(Assert.Single(page.Items).Id, CancellationToken.None);
        Assert.Equal(root.TraceId.ToHexString(), stored!.SourceMap[SwitchboardTelemetry.TraceIdKey]);
    }

    [Fact]
    public async Task A_queued_retry_gets_its_own_span_linked_to_the_message()
    {
        using var spans = new SpanCollector();
        await using var t = await TestEngine.CreateAsync();
        var id = Unique("otel-retry");
        var port = TestEngine.FreePort();
        await t.DeployAsync(Samples.Channel(id, destinations: new MllpDestination
        {
            Name = "emr", Host = "127.0.0.1", Port = port, TimeoutSeconds = 2,
            Queue = new QueueSettings { Mode = QueueMode.OnFailure, RetryIntervalSeconds = 1 },
        }));

        var result = await t.SendAsync(id, Samples.Adt());
        Assert.Equal(MessageStatus.Queued, result.Status);
        var receive = spans.Receive(id);
        var inline = Child(spans.InTrace(receive.TraceId), receive, "send emr");
        Assert.Equal("transient", inline.GetTagItem(Tags.Outcome));
        Assert.Equal(ActivityStatusCode.Error, inline.Status);
        Assert.Equal("mllp", inline.GetTagItem(Tags.ConnectorType));

        await using (new FakeReceiver(port))
            await t.WaitForAsync(result.MessageId, d => d.Message.Status == MessageStatus.Sent);

        var retry = Assert.Single(spans.Spans, s => s.OperationName == "send emr" && (string?)s.GetTagItem(Tags.ChannelId) == id
            && (string?)s.GetTagItem(Tags.Outcome) == "ok");
        Assert.Equal(true, retry.GetTagItem(Tags.Queued));
        Assert.True((int)retry.GetTagItem(Tags.Attempt)! >= 2);
        Assert.Equal(default, retry.ParentSpanId);
        Assert.NotEqual(receive.TraceId, retry.TraceId);
        var link = Assert.Single(retry.Links);
        Assert.Equal(receive.TraceId, link.Context.TraceId);
        Assert.Equal(receive.SpanId, link.Context.SpanId);
    }

    [Fact]
    public async Task A_failing_message_marks_its_spans_as_errors_with_the_reason()
    {
        using var spans = new SpanCollector();
        await using var t = await TestEngine.CreateAsync();
        var id = Unique("otel-broken");
        await t.DeployAsync(Samples.Channel(id, destinations: Samples.Capture()) with
        {
            Transformer = [new ScriptStep { Code = "throw new Error('ward code missing');" }],
        });

        var result = await t.SendAsync(id, Samples.Adt());

        Assert.Equal(MessageStatus.Error, result.Status);
        var receive = spans.Receive(id);
        Assert.Equal(ActivityStatusCode.Error, receive.Status);
        Assert.Contains("ward code missing", receive.StatusDescription);
        Assert.Equal("error", receive.GetTagItem(Tags.Status));
        var stage = Child(spans.InTrace(receive.TraceId), receive, "transform source");
        Assert.Equal(ActivityStatusCode.Error, stage.Status);
        Assert.DoesNotContain(spans.InTrace(receive.TraceId), s => s.OperationName.StartsWith("send ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_message_acknowledged_on_receipt_is_processed_in_a_child_of_its_receive_span()
    {
        using var spans = new SpanCollector();
        await using var t = await TestEngine.CreateAsync();
        var id = Unique("otel-early-ack");
        await t.DeployAsync(Samples.Channel(id, destinations: Samples.Capture()) with
        {
            Source = new ChannelSource { Response = ResponseMode.OnReceive },
        });

        var result = await t.SendAsync(id, Samples.Adt());
        await t.WaitForAsync(result.MessageId, d => d.Message.Status == MessageStatus.Sent);

        var receive = spans.Receive(id);
        Assert.Equal("received", receive.GetTagItem(Tags.Status));
        var process = await WaitForSpanAsync(spans, s => s.OperationName == $"process {id}");
        Assert.Equal(receive.TraceId, process.TraceId);
        Assert.Equal(receive.SpanId, process.ParentSpanId);
        Assert.Equal("ADT^A01", process.GetTagItem(Tags.MessageType));
        Child(spans.InTrace(receive.TraceId), process, "send capture");
    }

    [Fact]
    public async Task An_http_destination_sends_a_traceparent_header_for_the_send_span()
    {
        using var spans = new SpanCollector();
        await using var t = await TestEngine.CreateAsync();
        using var receiver = new HeaderRecorder();
        var id = Unique("otel-http");
        await t.DeployAsync(Samples.Channel(id, destinations: new HttpDestination { Name = "api", Url = $"http://127.0.0.1:{receiver.Port}/adt" }));

        var result = await t.SendAsync(id, Samples.Adt());

        Assert.Equal(MessageStatus.Sent, result.Status);
        var send = Child(spans.InTrace(spans.Receive(id).TraceId), spans.Receive(id), "send api");
        var header = await receiver.TraceParent.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(ActivityContext.TryParse(header, null, out var propagated), header);
        Assert.Equal(send.TraceId, propagated.TraceId);
        // the parent is the send span itself, or the HTTP client span under it when HttpClient instrumentation is active
        Assert.True(propagated.SpanId == send.SpanId || !spans.Spans.Any(s => s.SpanId == propagated.SpanId), header);
    }

    [Fact]
    public async Task Counters_histograms_and_the_queue_gauge_report_per_channel()
    {
        await using var t = await TestEngine.CreateAsync();
        var (id, queued) = (Unique("otel-metrics"), Unique("otel-backlog"));
        await t.DeployAsync(Samples.Channel(id, destinations: Samples.Capture("archive")) with
        {
            Filter = new FilterDefinition { Rules = [new FilterRule { Field = "MSH-9.2", Value = "A01" }] },
            Transformer = [new ScriptStep { Code = "if (msg.get('PID-3.1') == 'BOOM') throw new Error('bad MRN');" }],
        });
        await t.DeployAsync(Samples.Channel(queued, destinations: new MllpDestination
        {
            Name = "emr", Host = "127.0.0.1", Port = TestEngine.FreePort(), TimeoutSeconds = 1,
            Queue = new QueueSettings { Mode = QueueMode.Always, RetryIntervalSeconds = 60 },
        }));

        var measurements = new ConcurrentBag<(string Instrument, double Value, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) => { if (instrument.Meter.Name == SwitchboardTelemetry.Name) l.EnableMeasurementEvents(instrument); },
        };
        void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var map = new Dictionary<string, object?>();
            foreach (var tag in tags) map[tag.Key] = tag.Value;
            if (map.GetValueOrDefault(Tags.ChannelId) is string channel && (channel == id || channel == queued))
                measurements.Add((instrument.Name, value, map));
        }
        listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Record(i, v, tags));
        listener.SetMeasurementEventCallback<int>((i, v, tags, _) => Record(i, v, tags));
        listener.SetMeasurementEventCallback<double>((i, v, tags, _) => Record(i, v, tags));
        listener.Start();

        await t.SendAsync(id, Samples.Adt(trigger: "A01"));
        await t.SendAsync(id, Samples.Adt(trigger: "A08"));
        await t.SendAsync(id, Samples.Adt(mrn: "BOOM"));
        await t.SendAsync(queued, Samples.Adt());
        listener.RecordObservableInstruments();

        double Sum(string instrument, string channel) => measurements.Where(m => m.Instrument == instrument && (string?)m.Tags[Tags.ChannelId] == channel).Sum(m => m.Value);
        Assert.Equal(3, Sum("switchboard.messages.received", id));
        Assert.Equal(1, Sum("switchboard.messages.filtered", id));
        Assert.Equal(1, Sum("switchboard.messages.sent", id));
        Assert.Equal(1, Sum("switchboard.messages.errored", id));
        Assert.Equal(3, measurements.Count(m => m.Instrument == "switchboard.message.duration" && (string?)m.Tags[Tags.ChannelId] == id));
        var send = Assert.Single(measurements, m => m.Instrument == "switchboard.send.duration" && (string?)m.Tags[Tags.ChannelId] == id);
        Assert.Equal("archive", send.Tags[Tags.Destination]);
        Assert.Equal("ok", send.Tags[Tags.Outcome]);

        var depth = Assert.Single(measurements, m => m.Instrument == "switchboard.destination.queue_depth" && (string?)m.Tags[Tags.ChannelId] == queued);
        Assert.Equal("emr", depth.Tags[Tags.Destination]);
        Assert.Equal(1, depth.Value);
    }

    [Fact]
    public async Task A_reprocessed_message_starts_a_new_trace_linked_to_the_original()
    {
        using var spans = new SpanCollector();
        await using var t = await TestEngine.CreateAsync();
        var id = Unique("otel-reprocess");
        await t.DeployAsync(Samples.Channel(id, destinations: Samples.Capture()));
        var first = await t.SendAsync(id, Samples.Adt());
        var original = spans.Receive(id);

        var again = await t.Engine.ReprocessAsync(first.MessageId, CancellationToken.None);

        var replay = Assert.Single(spans.Spans, s => s.OperationName == $"receive {id}" && s.SpanId != original.SpanId);
        Assert.NotEqual(original.TraceId, replay.TraceId);
        var link = Assert.Single(replay.Links);
        Assert.Equal(original.SpanId, link.Context.SpanId);
        var stored = await t.Store.GetAsync(again!.MessageId, CancellationToken.None);
        Assert.Equal(replay.TraceId.ToHexString(), stored!.SourceMap[SwitchboardTelemetry.TraceIdKey]);
    }

    [Fact]
    public async Task A_listening_source_does_not_put_its_messages_in_the_trace_of_whoever_deployed_the_channel()
    {
        using var spans = new SpanCollector();
        await using var t = await TestEngine.CreateAsync();
        var id = Unique("otel-mllp-in");
        var port = TestEngine.FreePort();

        // a deploy usually runs inside a request span; the source's accept loop must not inherit it
        var deploy = new Activity("deploy").SetIdFormat(ActivityIdFormat.W3C).Start();
        await t.DeployAsync(Samples.Channel(id, new MllpSource { Host = "127.0.0.1", Port = port }, Samples.Capture()));
        deploy.Stop();
        Activity.Current = null;

        await using var sender = new MllpTestClient(port);
        await sender.SendAsync(Samples.Adt());

        var receive = await WaitForSpanAsync(spans, s => s.OperationName == $"receive {id}");
        Assert.NotEqual(deploy.TraceId, receive.TraceId);
        Assert.Equal(default, receive.ParentSpanId);
    }

    [Fact]
    public void Only_well_formed_ids_in_a_source_map_count_as_a_trace_context()
    {
        var context = SwitchboardTelemetry.ContextFrom(new Dictionary<string, object?>
        {
            [SwitchboardTelemetry.TraceIdKey] = "4bf92f3577b34da6a3ce929d0e0e4736",
            [SwitchboardTelemetry.SpanIdKey] = "00f067aa0ba902b7",
        });
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", context!.Value.TraceId.ToHexString());
        Assert.Equal("00f067aa0ba902b7", context.Value.SpanId.ToHexString());

        // a channel script may put its own values under the same keys
        Assert.Null(SwitchboardTelemetry.ContextFrom(new Dictionary<string, object?> { [SwitchboardTelemetry.TraceIdKey] = "order-17" }));
        Assert.Null(SwitchboardTelemetry.ContextFrom(new Dictionary<string, object?>
        {
            [SwitchboardTelemetry.TraceIdKey] = "zzf92f3577b34da6a3ce929d0e0e4736",
            [SwitchboardTelemetry.SpanIdKey] = "00f067aa0ba902b7",
        }));
    }

    private static async Task<Activity> WaitForSpanAsync(SpanCollector spans, Func<Activity, bool> match)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (spans.Spans.FirstOrDefault(match) is { } span) return span;
            await Task.Delay(20);
        }
        throw new TimeoutException("The span was not recorded.");
    }
}

/// <summary>A minimal HTTP/1.1 endpoint that answers 200 and keeps the traceparent header of the first request.</summary>
public sealed class HeaderRecorder : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public HeaderRecorder()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = ServeAsync();
    }

    public int Port { get; }

    public TaskCompletionSource<string?> TraceParent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task ServeAsync()
    {
        try
        {
            using var client = await _listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var reader = new StreamReader(stream, Encoding.ASCII);
            string? traceParent = null;
            var contentLength = 0;
            while (await reader.ReadLineAsync() is { Length: > 0 } line)
            {
                var colon = line.IndexOf(':');
                if (colon < 0) continue;
                var (name, value) = (line[..colon].Trim(), line[(colon + 1)..].Trim());
                if (name.Equals("traceparent", StringComparison.OrdinalIgnoreCase)) traceParent = value;
                if (name.Equals("content-length", StringComparison.OrdinalIgnoreCase)) contentLength = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
            }
            var body = new char[contentLength];
            await reader.ReadBlockAsync(body);
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray());
            TraceParent.TrySetResult(traceParent);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            TraceParent.TrySetException(ex);
        }
    }

    public void Dispose() => _listener.Stop();
}

public sealed class TelemetryServerTests
{
    private const string Orders = """
        {
          "id": "traced-orders",
          "name": "Traced orders",
          "dataType": "json",
          "source": { "type": "http", "path": "traced-orders" },
          "destinations": [{ "type": "script", "name": "accept", "code": "return 'ok';" }]
        }
        """;

    [Fact]
    public async Task An_http_source_continues_the_callers_trace_and_the_message_shows_the_trace_id()
    {
        using var spans = new SpanCollector();
        using var app = new SwitchboardApp(("traced-orders", Orders));
        var admin = await app.LoginAsync();
        await app.WaitForAsync(admin, "/api/dashboard", d => d.GetProperty("channels").GetArrayLength() == 1);

        var caller = ActivityTraceId.CreateRandom();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/in/traced-orders")
        {
            Content = new StringContent("""{"order":{"id":"T-1"}}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("traceparent", $"00-{caller.ToHexString()}-{ActivitySpanId.CreateRandom().ToHexString()}-01");
        (await app.CreateClient().SendAsync(request)).EnsureSuccessStatusCode();

        Assert.Single(spans.InTrace(caller), s => s.OperationName == "receive traced-orders");
        var page = await app.WaitForAsync(admin, "/api/messages?channel=traced-orders", p => p.GetProperty("items").GetArrayLength() == 1);
        var id = page.GetProperty("items")[0].GetProperty("id").GetInt64();
        var detail = await admin.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/messages/{id}");
        Assert.Equal(caller.ToHexString(), detail.GetProperty("sourceMap").GetProperty("traceId").GetString());
    }

    [Theory]
    [InlineData("localhost:4317")] // parses as a URI with the scheme "localhost"
    [InlineData("collector")]
    [InlineData("ftp://collector:4317")]
    public void An_otlp_endpoint_that_is_not_an_http_url_is_rejected_with_the_setting_name(string endpoint)
    {
        var options = new Switchboard.Server.Hosting.TelemetryOptions { Enabled = true, OtlpEndpoint = endpoint };
        var error = Assert.Throws<InvalidOperationException>(() =>
            Switchboard.Server.Hosting.TelemetrySetup.AddSwitchboardTelemetry(new Microsoft.Extensions.DependencyInjection.ServiceCollection(), options));
        Assert.Contains("Switchboard:Telemetry:OtlpEndpoint", error.Message);
    }

    [Fact]
    public async Task The_console_gets_the_trace_link_template_and_an_enabled_exporter_does_not_break_the_host()
    {
        using var app = new SwitchboardApp(("traced-orders", Orders));
        using var configured = app.WithWebHostBuilder(b =>
        {
            b.UseSetting("Switchboard:Telemetry:Enabled", "true");
            // nothing listens here: export fails quietly in the background and message flow must not notice
            b.UseSetting("Switchboard:Telemetry:OtlpEndpoint", $"http://127.0.0.1:{TestEngine.FreePort()}");
            b.UseSetting("Switchboard:Telemetry:TraceUrlTemplate", "http://localhost:16686/trace/{traceId}");
        });
        var client = configured.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = true });
        (await client.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = SwitchboardApp.AdminPassword })).EnsureSuccessStatusCode();

        var telemetry = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/telemetry");
        Assert.True(telemetry.GetProperty("enabled").GetBoolean());
        Assert.Equal("http://localhost:16686/trace/{traceId}", telemetry.GetProperty("traceUrlTemplate").GetString());

        await app.WaitForAsync(client, "/api/dashboard", d => d.GetProperty("channels").GetArrayLength() == 1);
        (await client.PostAsync("/in/traced-orders", new StringContent("""{"order":{"id":"T-2"}}"""))).EnsureSuccessStatusCode();
        var page = await app.WaitForAsync(client, "/api/messages?channel=traced-orders", p => p.GetProperty("items").GetArrayLength() == 1);
        var id = page.GetProperty("items")[0].GetProperty("id").GetInt64();
        var detail = await client.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/messages/{id}");
        Assert.Equal(32, detail.GetProperty("sourceMap").GetProperty("traceId").GetString()!.Length);
    }
}
