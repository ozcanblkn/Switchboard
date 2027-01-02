using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Switchboard.Channels;
using Switchboard.Connectors;
using Switchboard.Scripting;
using Switchboard.Storage;

namespace Switchboard.Pipeline;

public sealed record DestinationStatus(string Name, string Type, string Endpoint, bool Enabled, QueueMode QueueMode, int QueueDepth,
    string? LastError, DateTimeOffset? LastErrorAt, DateTimeOffset? LastSentAt, DestinationStatistics? Stats, ConnectorStatus? Connection = null);

public sealed record ChannelStatus(string Id, string Name, string? Description, IReadOnlyList<string> Tags, bool Enabled, ChannelState State,
    string? LastError, string DataType, string SourceType, string Source, DateTimeOffset? StartedAt, IReadOnlyList<DestinationStatus> Destinations,
    ConnectorStatus? SourceConnection = null)
{
    /// <summary>The console folder the channel is listed under; null when ungrouped.</summary>
    public string? Group { get; init; }
}

public sealed record TestStage(string Name, bool Accepted, string? FilterReason, string? Output, string? Error);

public sealed record TestResult(bool Parsed, string? ParseError, TestStage? Source, IReadOnlyList<TestStage> Destinations,
    IReadOnlyDictionary<string, object?> ChannelMap, IReadOnlyList<ScriptLogEntry> Log, string? Response);

/// <summary>
/// Hosts the deployed channels. Owns the shared services (scripting, lookups, connectors, global map) and routes
/// messages between channels.
/// </summary>
public sealed class ChannelEngine : IChannelRouter, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, ChannelRuntime> _channels = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _deployLock = new(1, 1);
    private readonly RuntimeServices _svc;
    private readonly ILogger _log;

    /// <param name="attachments">Where attachment handlers put what they extract; channels with a handler cannot start without one.</param>
    public ChannelEngine(IMessageStore store, HttpSourceRegistry httpSources, HttpClient http, ScriptLimits limits, ILoggerFactory loggers, TimeProvider? time = null,
        AttachmentStore? attachments = null)
    {
        Store = store;
        Templates = new CodeTemplateLibrary();
        Lookups = new LookupTables();
        _log = loggers.CreateLogger<ChannelEngine>();
        Scripts = new ScriptHost(limits, Templates, Lookups, this, loggers.CreateLogger("Switchboard.Script"));
        var steps = new StepRunner(Scripts, Lookups);
        var connectors = new ConnectorFactory(httpSources, http, this, Scripts, loggers);
        Attachments = attachments;
        _svc = new RuntimeServices(store, steps, Scripts, connectors, GlobalMap, loggers, time ?? TimeProvider.System, attachments, Configuration, GlobalScripts);
        SwitchboardTelemetry.Track(this);
    }

    public IMessageStore Store { get; }

    public ScriptHost Scripts { get; }

    public CodeTemplateLibrary Templates { get; }

    public LookupTables Lookups { get; }

    public ConcurrentDictionary<string, object?> GlobalMap { get; } = new();

    /// <summary>config/configuration.json, read by scripts and ${cfg:key} templates.</summary>
    public ConfigurationMap Configuration { get; } = new();

    /// <summary>The scripts in config/global/, run for every channel.</summary>
    public GlobalScripts GlobalScripts { get; } = new();

    public AttachmentStore? Attachments { get; }

    public IReadOnlyCollection<ChannelRuntime> Channels => [.. _channels.Values];

    public ChannelRuntime? Find(string id) => _channels.GetValueOrDefault(id);

    /// <summary>Deploys a channel, replacing a running version. An enabled channel takes its initial state; a channel
    /// that was running (or paused) before the redeploy comes back the same way.</summary>
    public async Task DeployAsync(ChannelDefinition definition, CancellationToken ct)
    {
        await _deployLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var previous = _channels.TryGetValue(definition.Id, out var existing) ? existing.State : (ChannelState?)null;
            if (existing is not null)
            {
                await existing.StopAsync(ct).ConfigureAwait(false);
                await existing.DisposeAsync().ConfigureAwait(false);
            }
            var runtime = new ChannelRuntime(definition, _svc);
            _channels[definition.Id] = runtime;
            bool? paused = previous switch
            {
                ChannelState.Started => false,
                ChannelState.Paused => true,
                _ when !definition.Enabled => null,
                _ => definition.InitialState switch
                {
                    ChannelInitialState.Started => false,
                    ChannelInitialState.Paused => true,
                    _ => null,
                },
            };
            if (paused is { } startPaused)
            {
                try
                {
                    await runtime.StartAsync(ct, startPaused).ConfigureAwait(false);
                    _log.LogInformation("Deployed {Channel} ({Source})", definition.Id, runtime.SourceEndpoint);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogError("Channel {Channel} failed to start: {Error}", definition.Id, ex.Message);
                }
            }
            else if (definition.Enabled)
            {
                await Store.AddEventAsync("info", definition.Id, "Deployed stopped (initial state)", ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _deployLock.Release();
        }
    }

    /// <summary>
    /// The order to deploy and start channels in: every channel after the channels in its <c>dependsOn</c>, otherwise
    /// in the order given. Dependencies outside the list are ignored, and a cycle (which validation refuses) is broken
    /// by falling back to the given order. Stop in the reverse order.
    /// </summary>
    public static IReadOnlyList<ChannelDefinition> DeployOrder(IEnumerable<ChannelDefinition> channels)
    {
        var all = channels.ToList();
        var byId = all.GroupBy(c => c.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var ordered = new List<ChannelDefinition>(all.Count);
        var done = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        void Visit(ChannelDefinition c)
        {
            if (done.Contains(c.Id) || !visiting.Add(c.Id)) return;
            foreach (var dependency in c.DependsOn)
                if (byId.TryGetValue(dependency, out var d)) Visit(d);
            visiting.Remove(c.Id);
            if (done.Add(c.Id)) ordered.Add(c);
        }
        foreach (var c in all) Visit(c);
        return ordered;
    }

    public async Task UndeployAsync(string id, CancellationToken ct)
    {
        await _deployLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_channels.TryRemove(id, out var runtime))
            {
                await runtime.StopAsync(ct).ConfigureAwait(false);
                await runtime.DisposeAsync().ConfigureAwait(false);
                await Store.AddEventAsync("info", id, "Undeployed", ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _deployLock.Release();
        }
    }

    public async Task<bool> StartAsync(string id, CancellationToken ct)
    {
        if (Find(id) is not { } c) return false;
        await c.StartAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> StopAsync(string id, CancellationToken ct)
    {
        if (Find(id) is not { } c) return false;
        await c.StopAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> PauseAsync(string id, CancellationToken ct)
    {
        if (Find(id) is not { } c) return false;
        await c.PauseAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task<string?> RouteAsync(string channelId, string content, IReadOnlyDictionary<string, object?> sourceMap, CancellationToken ct)
    {
        if (Find(channelId) is not { } target) throw new ChannelUnavailableException($"Channel '{channelId}' is not deployed.");
        if (target.Definition.Source is not ChannelSource) throw new ChannelUnavailableException($"Channel '{channelId}' does not have a channel source.");
        return await target.HandleInboundAsync(new InboundMessage(content, sourceMap) { Routed = true }, ct).ConfigureAwait(false);
    }

    /// <summary>Injects a message as if the channel's source had received it (operator "send message").</summary>
    public async Task<ProcessResult> SendAsync(string channelId, string content, CancellationToken ct)
    {
        if (Find(channelId) is not { } target) throw new ChannelUnavailableException($"Channel '{channelId}' is not deployed.");
        return await target.ReceiveAsync(new InboundMessage(content, new Dictionary<string, object?> { ["connector"] = "manual" }), ct).ConfigureAwait(false);
    }

    /// <summary>Runs a stored message through its channel again, as a new message that points back to the original.</summary>
    public Task<ProcessResult?> ReprocessAsync(long messageId, CancellationToken ct) => ReprocessAsync(messageId, null, false, ct);

    /// <summary>
    /// Runs a stored message through its channel again. <paramref name="destinations"/> limits it to those
    /// destinations (the others are recorded as not selected); null sends it to all. With <paramref name="overwrite"/>
    /// the message keeps its id and its earlier results are replaced; only the chosen destinations are run again and
    /// the others keep what they recorded. A message still queued or waiting to be processed cannot be overwritten.
    /// </summary>
    /// <exception cref="ReprocessException">The destinations are unknown, or the message cannot be overwritten now.</exception>
    public async Task<ProcessResult?> ReprocessAsync(long messageId, IReadOnlyCollection<string>? destinations, bool overwrite, CancellationToken ct)
    {
        if (await Store.GetAsync(messageId, ct).ConfigureAwait(false) is not { Raw: { } raw } original) return null;
        if (Find(original.Message.ChannelId) is not { } target) throw new ChannelUnavailableException($"Channel '{original.Message.ChannelId}' is not deployed.");
        if (destinations is not null)
        {
            var unknown = destinations.Where(n => target.Definition.Destinations.All(d => d.Name != n)).ToList();
            if (unknown.Count > 0) throw new ReprocessException($"Channel '{target.Definition.Id}' has no destination named {string.Join(", ", unknown.Select(n => $"'{n}'"))}.");
            if (destinations.Count == 0) throw new ReprocessException("Choose at least one destination.");
        }
        var sourceMap = new Dictionary<string, object?>(original.SourceMap);
        sourceMap.Remove(ChannelRuntime.ReprocessDestinationsKey);
        sourceMap.Remove(ChannelRuntime.ReprocessOverwriteKey);
        if (destinations is not null) sourceMap[ChannelRuntime.ReprocessDestinationsKey] = destinations.ToArray();
        if (!overwrite)
        {
            sourceMap["reprocessedFrom"] = messageId;
            return await target.ReceiveAsync(new InboundMessage(raw, sourceMap), ct).ConfigureAwait(false);
        }
        if (original.Message.Status == MessageStatus.Received || original.Destinations.Any(d => d.Status == MessageStatus.Queued))
            throw new ReprocessException($"Message {messageId} is still being processed or has queued deliveries; wait for them, or reprocess it as a new message.");
        sourceMap[ChannelRuntime.ReprocessOverwriteKey] = true;
        return await target.ReceiveAsync(new InboundMessage(raw, sourceMap) { OverwriteMessageId = messageId }, ct).ConfigureAwait(false);
    }

    /// <summary>Dry run: filters and transformers of the source and every destination, nothing stored or sent.</summary>
    public TestResult Test(ChannelDefinition channel, string message)
    {
        var log = new ScriptLog();
        var maps = new MessageMaps(GlobalMap, new ConcurrentDictionary<string, object?>(), new Dictionary<string, object?> { ["connector"] = "test" }) { Configuration = Configuration };
        MessageContent content;
        try
        {
            content = MessageContent.Parse(message, channel.DataType, channel.Delimited);
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or System.Xml.XmlException)
        {
            return new TestResult(false, ex.Message, null, [], maps.ChannelMap, log.Entries, null);
        }

        var ctx = new MessageContext(channel, 0, content, maps) { DestinationSet = new DestinationSet(channel.Destinations.Select(d => d.Name)) };
        var source = RunStage("Source", channel.Filter, channel.Transformer, ctx, log);
        var destinations = new List<TestStage>();
        if (source.Accepted && source.Error is null)
        {
            foreach (var d in channel.Destinations.Where(d => d.Enabled))
                destinations.Add(ctx.DestinationSet.Contains(d.Name)
                    ? RunStage(d.Name, d.Filter, d.Transformer, ctx.ForDestination(d.Name), log)
                    : new TestStage(d.Name, false, "Removed from the destination set", null, null));
        }
        var response = content is Hl7Content hl7 && channel.Source.Response != ResponseMode.None
            ? Hl7.Acknowledgement.Generate(hl7.Message, source.Error is null && destinations.All(d => d.Error is null) ? Hl7.AckCode.Accept : Hl7.AckCode.Error,
                source.Error ?? destinations.FirstOrDefault(d => d.Error is not null)?.Error, channel.Source.Ack)
            : null;
        return new TestResult(true, null, source, destinations, maps.ChannelMap, log.Entries, response);
    }

    private TestStage RunStage(string name, FilterDefinition? filter, IReadOnlyList<TransformStep> steps, MessageContext ctx, ScriptLog log)
    {
        try
        {
            var outcome = _svc.Steps.Evaluate(filter, ctx, log);
            if (!outcome.Accepted) return new TestStage(name, false, outcome.Reason, null, null);
            _svc.Steps.Transform(steps, ctx, log);
            return new TestStage(name, true, null, ctx.Encoded, null);
        }
        catch (Exception ex) when (ex is ScriptException or StepException or InvalidOperationException or FormatException or ArgumentException)
        {
            return new TestStage(name, true, null, null, ex.Message);
        }
    }

    public async Task<IReadOnlyList<ChannelStatus>> StatusAsync(CancellationToken ct)
    {
        var list = new List<ChannelStatus>();
        foreach (var c in _channels.Values.OrderBy(c => c.Definition.Name, StringComparer.OrdinalIgnoreCase))
            list.Add(await StatusAsync(c, ct).ConfigureAwait(false));
        return list;
    }

    public async Task<ChannelStatus> StatusAsync(ChannelRuntime c, CancellationToken ct)
    {
        var d = c.Definition;
        var destinations = new List<DestinationStatus>();
        var counts = await Store.DestinationStatisticsAsync(d.Id, ct).ConfigureAwait(false);
        foreach (var (dest, i) in d.Destinations.Select((x, i) => (x, i)))
        {
            var runtime = c.Destinations.Count > i ? c.Destinations[i] : null;
            var depth = await Store.QueueDepthAsync(d.Id, dest.Name, ct).ConfigureAwait(false);
            destinations.Add(new DestinationStatus(dest.Name, TypeName(dest), ConnectorFactory.DescribeDestination(dest), dest.Enabled, dest.Queue.Mode,
                depth, runtime?.LastError, runtime?.LastErrorAt, runtime?.LastSentAt, counts.GetValueOrDefault(dest.Name),
                runtime is { Disabled: false } ? runtime.Activity.Snapshot(depth) : null));
        }
        return new ChannelStatus(d.Id, d.Name, d.Description, d.Tags, d.Enabled, c.State, c.LastError, d.DataType.ToString().ToLowerInvariant(),
            TypeName(d.Source), c.SourceEndpoint, c.StartedAt, destinations, c.SourceActivity.Snapshot()) { Group = d.Group };
    }

    public static string TypeName(object connector) =>
        connector.GetType().Name.Replace("Source", "", StringComparison.Ordinal).Replace("Destination", "", StringComparison.Ordinal).ToLowerInvariant();

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        // the host stops it on shutdown and the container disposes it again afterwards
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        SwitchboardTelemetry.Untrack(this);
        // dependents first, so nothing routes into a channel that has already stopped
        var order = DeployOrder(_channels.Values.Select(c => c.Definition)).Reverse().Select(d => _channels[d.Id]).ToList();
        foreach (var c in order)
        {
            try
            {
                await c.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning("Stopping {Channel}: {Error}", c.Definition.Id, ex.Message);
            }
            await c.DisposeAsync().ConfigureAwait(false);
        }
        _channels.Clear();
    }
}
