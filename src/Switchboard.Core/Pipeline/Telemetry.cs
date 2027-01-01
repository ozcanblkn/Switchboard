using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Switchboard.Channels;
using Switchboard.Connectors;
using Switchboard.Storage;

namespace Switchboard.Pipeline;

/// <summary>
/// Traces and metrics for the pipeline, built only on <see cref="System.Diagnostics"/> so the core does not depend on
/// an OpenTelemetry SDK. The host decides whether anything listens: without a listener <see cref="ActivitySource.StartActivity(string, ActivityKind)"/>
/// returns null and instruments skip their work, so a disabled setup costs a null check per stage.
/// </summary>
public static class SwitchboardTelemetry
{
    /// <summary>Name of both the <see cref="ActivitySource"/> and the <see cref="Meter"/>.</summary>
    public const string Name = "Switchboard";

    /// <summary>sourceMap keys that tie a stored message to its span, so the console can link to the trace.</summary>
    public const string TraceIdKey = "traceId";
    public const string SpanIdKey = "spanId";

    private static readonly string? Version = typeof(SwitchboardTelemetry).Assembly.GetName().Version?.ToString(3);

    public static readonly ActivitySource Source = new(Name, Version);

    public static readonly Meter Meter = new(Name, Version);

    /// <summary>Attribute names on spans and measurements.</summary>
    public static class Tags
    {
        public const string ChannelId = "switchboard.channel.id";
        public const string MessageId = "switchboard.message.id";
        public const string DataType = "switchboard.message.data_type";
        public const string MessageType = "switchboard.message.type";
        public const string ControlId = "switchboard.message.control_id";
        public const string Status = "switchboard.message.status";
        public const string Stage = "switchboard.stage";
        public const string FilterAccepted = "switchboard.filter.accepted";
        public const string FilterReason = "switchboard.filter.reason";
        public const string Destination = "switchboard.destination.name";
        public const string ConnectorType = "switchboard.destination.type";
        public const string Attempt = "switchboard.send.attempt";
        public const string Outcome = "switchboard.send.outcome";
        public const string Queued = "switchboard.send.queued";
    }

    // Processing a message takes milliseconds; sends can wait for a slow receiver up to its timeout.
    private static readonly double[] DurationBuckets = [0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30];

    internal static readonly Counter<long> Received = Meter.CreateCounter<long>("switchboard.messages.received", "{message}",
        "Messages accepted by a channel source.");

    internal static readonly Counter<long> Filtered = Meter.CreateCounter<long>("switchboard.messages.filtered", "{message}",
        "Messages the source filter did not accept.");

    internal static readonly Counter<long> Sent = Meter.CreateCounter<long>("switchboard.messages.sent", "{message}",
        "Messages a destination delivered, inline or from its queue.");

    internal static readonly Counter<long> Errored = Meter.CreateCounter<long>("switchboard.messages.errored", "{message}",
        "Messages that failed on the source side (no destination attribute) or deliveries that failed for good.");

    internal static readonly Histogram<double> ProcessingDuration = Meter.CreateHistogram("switchboard.message.duration", "s",
        "Time from receipt to the stored result of the source side and every inline destination.",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = DurationBuckets });

    internal static readonly Histogram<double> SendDuration = Meter.CreateHistogram("switchboard.send.duration", "s",
        "Time one send attempt took, including the response transformer.",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = DurationBuckets });

    private static readonly ConcurrentDictionary<ChannelEngine, byte> Engines = new();

    static SwitchboardTelemetry()
    {
        Meter.CreateObservableGauge("switchboard.destination.queue_depth", ObserveQueueDepth, "{message}", "Messages waiting in a destination queue.");
    }

    internal static void Track(ChannelEngine engine) => Engines.TryAdd(engine, 0);

    internal static void Untrack(ChannelEngine engine) => Engines.TryRemove(engine, out _);

    /// <summary>
    /// Queue depth lives in the store, not in memory, so it stays right across restarts and operator actions. The
    /// callback only runs when an exporter collects (typically once a minute), which makes a blocking count query
    /// per destination acceptable here.
    /// </summary>
    private static IEnumerable<Measurement<int>> ObserveQueueDepth()
    {
        var measurements = new List<Measurement<int>>();
        foreach (var engine in Engines.Keys)
        {
            foreach (var channel in engine.Channels)
            {
                // a copy: stopping a channel clears its live list, which would fail the whole collection mid-loop
                foreach (var destination in channel.Destinations.ToArray())
                {
                    try
                    {
                        var depth = engine.Store.QueueDepthAsync(channel.Definition.Id, destination.Definition.Name, CancellationToken.None).GetAwaiter().GetResult();
                        measurements.Add(new Measurement<int>(depth,
                            new KeyValuePair<string, object?>(Tags.ChannelId, channel.Definition.Id),
                            new KeyValuePair<string, object?>(Tags.Destination, destination.Definition.Name)));
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or System.Data.Common.DbException)
                    {
                        // the channel is being redeployed or the store is shutting down; the next collection catches up
                    }
                }
            }
        }
        return measurements;
    }

    /// <summary>The span for a message a channel source accepted. It continues <paramref name="inbound"/>'s remote
    /// parent if it has one, otherwise the ambient span (an upstream channel's send, an HTTP request).</summary>
    internal static Activity? StartReceive(ChannelDefinition channel, InboundMessage inbound)
    {
        if (!Source.HasListeners()) return null;
        ActivityLink[]? links = ContextFrom(inbound.SourceMap) is { } earlier ? [new ActivityLink(earlier)] : null;
        var activity = Source.StartActivity($"receive {channel.Id}", ActivityKind.Server, inbound.Parent ?? default, links: links);
        if (activity is { IsAllDataRequested: true })
        {
            activity.SetTag(Tags.ChannelId, channel.Id);
            activity.SetTag(Tags.DataType, channel.DataType.ToString().ToLowerInvariant());
        }
        return activity;
    }

    /// <summary>The span for processing a message that was acknowledged on receipt and picked up later by the
    /// channel's worker: a child of the receive span, which has already ended.</summary>
    internal static Activity? StartDeferredProcess(ChannelDefinition channel, PendingMessage pending)
    {
        if (!Source.HasListeners()) return null;
        var parent = ContextFrom(pending.SourceMap);
        Activity.Current = null; // the worker may have inherited whatever was current when the channel started
        var activity = Source.StartActivity($"process {channel.Id}", ActivityKind.Internal, parent ?? default);
        if (activity is { IsAllDataRequested: true })
        {
            activity.SetTag(Tags.ChannelId, channel.Id);
            activity.SetTag(Tags.MessageId, pending.Id);
            activity.SetTag(Tags.DataType, channel.DataType.ToString().ToLowerInvariant());
        }
        return activity;
    }

    /// <summary>Filter and transformer of the source (<paramref name="destination"/> null) or of one destination.</summary>
    internal static Activity? StartStage(string? destination)
    {
        if (!Source.HasListeners()) return null;
        var activity = Source.StartActivity(destination is null ? "transform source" : $"transform {destination}");
        if (activity is { IsAllDataRequested: true })
        {
            activity.SetTag(Tags.Stage, destination is null ? "source" : "destination");
            if (destination is not null) activity.SetTag(Tags.Destination, destination);
        }
        return activity;
    }

    internal static void EndStage(Activity? stage, FilterOutcome filter)
    {
        if (stage is null) return;
        stage.SetTag(Tags.FilterAccepted, filter.Accepted);
        if (filter.Reason is not null) stage.SetTag(Tags.FilterReason, filter.Reason);
        stage.Dispose();
    }

    internal static void FailStage(Activity? stage, string error)
    {
        if (stage is null) return;
        stage.SetStatus(ActivityStatusCode.Error, error);
        stage.Dispose();
    }

    /// <summary>Tags the message span with what parsing learned about the message.</summary>
    internal static void Describe(Activity? span, MessageContent content)
    {
        if (span is not { IsAllDataRequested: true }) return;
        span.SetTag(Tags.MessageType, content.Summary);
        if (content.CorrelationId is { } controlId) span.SetTag(Tags.ControlId, controlId);
    }

    /// <summary>A send attempt. Inline attempts are children of the message span; queued attempts run later on the
    /// destination's worker and start their own trace with a link back to the message, so a retry hours later does
    /// not stretch the original trace.</summary>
    internal static Activity? StartSend(DestinationDefinition destination, string channelId, long messageId, int attempt, bool queued, ActivityContext? origin = null)
    {
        if (!Source.HasListeners()) return null;
        Activity? activity;
        if (queued)
        {
            Activity.Current = null; // a queued attempt is not part of whatever was current when the worker started
            ActivityLink[]? links = origin is { } o ? [new ActivityLink(o)] : null;
            activity = Source.StartActivity($"send {destination.Name}", ActivityKind.Client, default(ActivityContext), links: links);
        }
        else
        {
            activity = Source.StartActivity($"send {destination.Name}", ActivityKind.Client);
        }
        if (activity is { IsAllDataRequested: true })
        {
            activity.SetTag(Tags.ChannelId, channelId);
            activity.SetTag(Tags.MessageId, messageId);
            activity.SetTag(Tags.Destination, destination.Name);
            activity.SetTag(Tags.ConnectorType, ChannelEngine.TypeName(destination));
            activity.SetTag(Tags.Attempt, attempt);
            activity.SetTag(Tags.Queued, queued);
        }
        return activity;
    }

    internal static string Outcome(SendResult result) => result.Success ? "ok" : result.Retryable ? "transient" : "permanent";

    internal static void RecordSend(Activity? activity, SendResult result, string channelId, string destination, TimeSpan elapsed)
    {
        var outcome = Outcome(result);
        if (activity is not null)
        {
            activity.SetTag(Tags.Outcome, outcome);
            if (!result.Success) activity.SetStatus(ActivityStatusCode.Error, result.Error);
        }
        SendDuration.Record(elapsed.TotalSeconds,
            new KeyValuePair<string, object?>(Tags.ChannelId, channelId),
            new KeyValuePair<string, object?>(Tags.Destination, destination),
            new KeyValuePair<string, object?>(Tags.Outcome, outcome));
    }

    /// <summary>Copies the source map with the span's ids added; returns it unchanged when nothing is traced.</summary>
    internal static IReadOnlyDictionary<string, object?> Stamp(IReadOnlyDictionary<string, object?> sourceMap, Activity? activity)
    {
        if (activity is null) return sourceMap;
        return new Dictionary<string, object?>(sourceMap, StringComparer.Ordinal)
        {
            [TraceIdKey] = activity.TraceId.ToHexString(),
            [SpanIdKey] = activity.SpanId.ToHexString(),
        };
    }

    /// <summary>The span context a stored message was received under, from the ids <see cref="Stamp"/> wrote.</summary>
    public static ActivityContext? ContextFrom(IReadOnlyDictionary<string, object?> sourceMap)
    {
        if (sourceMap.GetValueOrDefault(TraceIdKey) is not string traceId || traceId.Length != 32) return null;
        if (sourceMap.GetValueOrDefault(SpanIdKey) is not string spanId || spanId.Length != 16) return null;
        try
        {
            return new ActivityContext(ActivityTraceId.CreateFromString(traceId), ActivitySpanId.CreateFromString(spanId), ActivityTraceFlags.Recorded);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null; // not hex: someone else put a value under the same key
        }
    }

    internal static KeyValuePair<string, object?> Channel(string channelId) => new(Tags.ChannelId, channelId);

    internal static KeyValuePair<string, object?> Destination(string name) => new(Tags.Destination, name);
}
