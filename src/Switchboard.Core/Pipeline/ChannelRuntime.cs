using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Switchboard.Channels;
using Switchboard.Connectors;
using Switchboard.Hl7;
using Switchboard.Scripting;
using Switchboard.Storage;

namespace Switchboard.Pipeline;

public enum ChannelState { Stopped, Starting, Started, Paused, Stopping, Failed }

public sealed record ProcessResult(long MessageId, MessageStatus Status, string? Response, string? Error)
{
    /// <summary>Set when the source split the payload: the id every part shares, and the parts' message ids in order.</summary>
    public string? BatchId { get; init; }

    public IReadOnlyList<long>? BatchMessageIds { get; init; }
}

/// <summary>Services a channel runtime needs; one instance per engine.</summary>
public sealed record RuntimeServices(IMessageStore Store, StepRunner Steps, ScriptHost Scripts, ConnectorFactory Connectors,
    ConcurrentDictionary<string, object?> GlobalMap, ILoggerFactory LoggerFactory, TimeProvider Time);

/// <summary>
/// A deployed channel: source connector, pipeline and one queue worker per destination.
/// <para>Processing order for a message: store raw → parse → source filter → source transformer → for each destination
/// in order: filter → transformer → send (inline, or via its queue) → build the sender's response → store results.</para>
/// <para>Ordering guarantee: per destination, messages are delivered in the order they were accepted. Once a destination
/// has anything queued, new messages join the queue instead of being sent inline, so a retry is never overtaken.</para>
/// </summary>
public sealed class ChannelRuntime : IAsyncDisposable
{
    private readonly RuntimeServices _svc;
    private readonly ILogger _log;
    private readonly ConcurrentDictionary<string, object?> _globalChannelMap = new();
    private readonly List<DestinationRuntime> _destinations = [];
    private ISourceConnector? _source;
    private CancellationTokenSource? _cts;
    private Channel<PendingMessage>? _sourceQueue;
    private Task? _sourceQueueWorker;

    public ChannelRuntime(ChannelDefinition definition, RuntimeServices services)
    {
        Definition = definition;
        _svc = services;
        _log = services.LoggerFactory.CreateLogger($"Switchboard.Channel.{definition.Id}");
    }

    public ChannelDefinition Definition { get; }

    public ChannelState State { get; private set; } = ChannelState.Stopped;

    public string? LastError { get; private set; }

    public string SourceEndpoint => _source?.Endpoint ?? _svc.Connectors.DescribeSource(Definition.Source);

    public IReadOnlyList<DestinationRuntime> Destinations => _destinations;

    public DateTimeOffset? StartedAt { get; private set; }

    public async Task StartAsync(CancellationToken ct)
    {
        if (State is ChannelState.Started) return;
        // The source loop and the workers started below capture the current execution context and outlive the caller,
        // typically a deploy request. Without this they would inherit its span, and every message a listening source
        // receives would join that request's long-finished trace. The change stays local to this async method.
        Activity.Current = null;
        if (State is ChannelState.Paused)
        {
            await StartSourceAsync(ct).ConfigureAwait(false);
            State = ChannelState.Started;
            return;
        }
        State = ChannelState.Starting;
        try
        {
            _cts = new CancellationTokenSource();
            if (Definition.DeployScript is { Length: > 0 } deploy)
                _svc.Scripts.RunDeploy(deploy, Definition, NewMaps(null), new ScriptLog());

            foreach (var (d, i) in Definition.Destinations.Select((d, i) => (d, i)))
            {
                var runtime = new DestinationRuntime(this, d, i, d.Enabled ? _svc.Connectors.CreateDestination(d) : null, _svc, _log);
                _destinations.Add(runtime);
                runtime.StartWorker(_cts.Token);
            }

            if (Definition.Source.Response == ResponseMode.OnReceive)
            {
                _sourceQueue = Channel.CreateUnbounded<PendingMessage>(new UnboundedChannelOptions { SingleReader = true });
                _sourceQueueWorker = DrainSourceQueue(_cts.Token);
                // anything acknowledged but not processed before the last shutdown is picked up first
                foreach (var pending in await _svc.Store.UnprocessedAsync(Definition.Id, ct).ConfigureAwait(false))
                    _sourceQueue.Writer.TryWrite(pending);
            }

            await StartSourceAsync(ct).ConfigureAwait(false);
            State = ChannelState.Started;
            StartedAt = _svc.Time.GetUtcNow();
            LastError = null;
            await _svc.Store.AddEventAsync("info", Definition.Id, $"Started ({SourceEndpoint})", ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastError = ex.Message;
            await StopInternalAsync().ConfigureAwait(false);
            State = ChannelState.Failed;
            await _svc.Store.AddEventAsync("error", Definition.Id, $"Failed to start: {ex.Message}", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Stops accepting new messages; queues keep draining.</summary>
    public async Task PauseAsync(CancellationToken ct)
    {
        if (State != ChannelState.Started) return;
        if (_source is not null) await _source.StopAsync(ct).ConfigureAwait(false);
        State = ChannelState.Paused;
        await _svc.Store.AddEventAsync("info", Definition.Id, "Paused", ct).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (State is ChannelState.Stopped) return;
        State = ChannelState.Stopping;
        if (Definition.UndeployScript is { Length: > 0 } undeploy)
        {
            try
            {
                _svc.Scripts.RunDeploy(undeploy, Definition, NewMaps(null), new ScriptLog());
            }
            catch (ScriptException ex)
            {
                _log.LogError("Undeploy script failed: {Error}", ex.Message);
                await _svc.Store.AddEventAsync("error", Definition.Id, $"Undeploy script failed: {ex.Message}", ct).ConfigureAwait(false);
            }
        }
        await StopInternalAsync().ConfigureAwait(false);
        State = ChannelState.Stopped;
        await _svc.Store.AddEventAsync("info", Definition.Id, "Stopped", ct).ConfigureAwait(false);
    }

    private async Task StartSourceAsync(CancellationToken ct)
    {
        if (Definition.Source is ChannelSource) return; // fed by the router
        _source ??= _svc.Connectors.CreateSource(Definition, NewMaps(null));
        await _source.StartAsync(HandleInboundAsync, _cts!.Token).ConfigureAwait(false);
    }

    private async Task StopInternalAsync()
    {
        if (_source is not null)
        {
            await _source.DisposeAsync().ConfigureAwait(false);
            _source = null;
        }
        if (_cts is not null) await _cts.CancelAsync().ConfigureAwait(false);
        _sourceQueue?.Writer.TryComplete();
        if (_sourceQueueWorker is not null) await _sourceQueueWorker.ConfigureAwait(false);
        foreach (var d in _destinations) await d.DisposeAsync().ConfigureAwait(false);
        _destinations.Clear();
        _cts?.Dispose();
        _cts = null;
    }

    /// <summary>Entry point for source connectors and the channel router.</summary>
    public async Task<string?> HandleInboundAsync(InboundMessage inbound, CancellationToken ct) =>
        (await ReceiveAsync(inbound, ct).ConfigureAwait(false)).Response;

    public async Task<ProcessResult> ReceiveAsync(InboundMessage inbound, CancellationToken ct)
    {
        if (State is not (ChannelState.Started or ChannelState.Paused or ChannelState.Starting))
            throw new ChannelUnavailableException($"Channel '{Definition.Id}' is {State.ToString().ToLowerInvariant()}.");

        // a reprocessed message is one part already; splitting it again would turn an array element into its fields
        if (Definition.Source.Batch is { } batch && !inbound.SourceMap.ContainsKey("reprocessedFrom") && !inbound.SourceMap.ContainsKey(BatchSplitter.BatchIdKey))
            return await ReceiveBatchAsync(inbound, batch, ct).ConfigureAwait(false);
        return await ReceiveOneAsync(inbound, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Splits the payload and receives each part as a message of its own, one after the other, so parts keep their
    /// order in every destination queue. The sender gets one response: the first failed part's, or else the last
    /// part's. A payload that cannot be split is stored whole as one failed message, so nothing is lost silently.
    /// </summary>
    private async Task<ProcessResult> ReceiveBatchAsync(InboundMessage inbound, BatchSettings batch, CancellationToken ct)
    {
        IReadOnlyList<string> parts;
        try
        {
            parts = BatchSplitter.Split(inbound.Content, batch, Definition.Delimited,
                (code, text) => _svc.Scripts.RunSplitter(code, Definition, NewMaps(inbound.SourceMap), text, new ScriptLog()));
        }
        catch (Exception ex) when (ex is FormatException or ScriptException)
        {
            return await RejectBatchAsync(inbound, $"Could not split the batch: {ex.Message}", ct).ConfigureAwait(false);
        }
        if (parts.Count == 0) return await RejectBatchAsync(inbound, "The batch holds no messages.", ct).ConfigureAwait(false);

        var batchId = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var results = new List<ProcessResult>(parts.Count);
        foreach (var (part, i) in parts.Select((p, i) => (p, i)))
        {
            var sourceMap = new Dictionary<string, object?>(inbound.SourceMap)
            {
                [BatchSplitter.BatchIdKey] = batchId,
                [BatchSplitter.BatchIndexKey] = i,
                [BatchSplitter.BatchSizeKey] = parts.Count,
            };
            results.Add(await ReceiveOneAsync(inbound with { Content = part, SourceMap = sourceMap }, ct).ConfigureAwait(false));
        }
        var reported = results.FirstOrDefault(r => r.Status == MessageStatus.Error) ?? results[^1];
        return reported with { BatchId = batchId, BatchMessageIds = [.. results.Select(r => r.MessageId)] };
    }

    private async Task<ProcessResult> RejectBatchAsync(InboundMessage inbound, string error, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var id = await _svc.Store.InsertAsync(new NewMessage(Definition.Id, _svc.Time.GetUtcNow(), inbound.Content, inbound.SourceMap, true), ct).ConfigureAwait(false);
        SwitchboardTelemetry.Received.Add(1, SwitchboardTelemetry.Channel(Definition.Id));
        var response = Definition.Source.Response == ResponseMode.None ? null
            : Definition.DataType == DataType.Hl7v2 ? Acknowledgement.CreateForUnparseable(AckCode.Reject, error) : error;
        await CompleteAsync(id, new SourceResult { Status = MessageStatus.Error, Error = error, Response = response }, started, Definition.Storage.StoreContent, ct).ConfigureAwait(false);
        inbound.Outcome?.Record(MessageStatus.Error, error);
        SwitchboardTelemetry.Errored.Add(1, SwitchboardTelemetry.Channel(Definition.Id));
        return new ProcessResult(id, MessageStatus.Error, response, error);
    }

    private async Task<ProcessResult> ReceiveOneAsync(InboundMessage inbound, CancellationToken ct)
    {
        using var span = SwitchboardTelemetry.StartReceive(Definition, inbound);
        try
        {
            var sourceMap = SwitchboardTelemetry.Stamp(inbound.SourceMap, span);
            var receivedAt = _svc.Time.GetUtcNow();
            var id = await _svc.Store.InsertAsync(new NewMessage(Definition.Id, receivedAt, inbound.Content, sourceMap,
                Definition.Storage.StoreContent || Definition.Source.Response == ResponseMode.OnReceive), ct).ConfigureAwait(false);
            SwitchboardTelemetry.Received.Add(1, SwitchboardTelemetry.Channel(Definition.Id));
            span?.SetTag(SwitchboardTelemetry.Tags.MessageId, id);

            if (Definition.Source.Response == ResponseMode.OnReceive && _sourceQueue is not null)
            {
                // durable first, then acknowledge: the message is in the store, so a crash after the ACK loses nothing
                _sourceQueue.Writer.TryWrite(new PendingMessage(id, receivedAt, inbound.Content, sourceMap));
                span?.SetTag(SwitchboardTelemetry.Tags.Status, "received");
                inbound.Outcome?.Record(MessageStatus.Received, null);
                return new ProcessResult(id, MessageStatus.Received, AutoAck(inbound.Content, AckCode.Accept, null), null);
            }

            var result = await ProcessAsync(new PendingMessage(id, receivedAt, inbound.Content, sourceMap), span, ct, inbound.Outcome).ConfigureAwait(false);
            inbound.Outcome?.Record(result.Status, result.Error);
            return Definition.Source.Response == ResponseMode.None ? result with { Response = null } : result;
        }
        catch (Exception ex) when (span is not null)
        {
            span.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    private async Task DrainSourceQueue(CancellationToken ct)
    {
        try
        {
            await foreach (var pending in _sourceQueue!.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    using var span = SwitchboardTelemetry.StartDeferredProcess(Definition, pending);
                    await ProcessAsync(pending, span, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogError(ex, "Message {Id} failed outside the pipeline", pending.Id);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Runs the pipeline and reports its outcome on the message span and the duration histogram.</summary>
    /// <param name="outcome">Given only while the sender waits for the reply; a deferred message has nobody to tell.</param>
    private async Task<ProcessResult> ProcessAsync(PendingMessage pending, Activity? span, CancellationToken ct, InboundOutcome? outcome = null)
    {
        var started = Stopwatch.GetTimestamp();
        ProcessResult result;
        try
        {
            result = await ProcessCoreAsync(pending, span, ct, outcome).ConfigureAwait(false);
        }
        catch (Exception ex) when (span is not null)
        {
            span.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }

        if (span is null && !SwitchboardTelemetry.ProcessingDuration.Enabled) return result;
        var status = result.Status.ToString().ToLowerInvariant();
        SwitchboardTelemetry.ProcessingDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds,
            SwitchboardTelemetry.Channel(Definition.Id), new KeyValuePair<string, object?>(SwitchboardTelemetry.Tags.Status, status));
        if (span is not null)
        {
            span.SetTag(SwitchboardTelemetry.Tags.Status, status);
            if (result.Status == MessageStatus.Error) span.SetStatus(ActivityStatusCode.Error, result.Error);
        }
        return result;
    }

    private async Task<ProcessResult> ProcessCoreAsync(PendingMessage pending, Activity? span, CancellationToken ct, InboundOutcome? outcome)
    {
        var started = Stopwatch.GetTimestamp();
        var log = new ScriptLog();
        var maps = NewMaps(pending.SourceMap);
        var storeContent = Definition.Storage.StoreContent;

        var raw = pending.Raw;
        if (Definition.Preprocessor is { Length: > 0 } preprocessor)
        {
            try
            {
                raw = _svc.Scripts.RunPreprocessor(preprocessor, Definition, maps, raw, log);
            }
            catch (ScriptException ex)
            {
                var error = $"Preprocessor: {ex.Message}";
                var response = Definition.Source.Response == ResponseMode.None ? null : AutoAck(pending.Raw, AckCode.Error, error);
                await CompleteAsync(pending.Id, new SourceResult { Status = MessageStatus.Error, Error = error, Response = response, Log = log.Entries }, started, storeContent, ct, pending.SourceMap).ConfigureAwait(false);
                SwitchboardTelemetry.Errored.Add(1, SwitchboardTelemetry.Channel(Definition.Id));
                return new ProcessResult(pending.Id, MessageStatus.Error, response, error);
            }
        }

        MessageContent content;
        try
        {
            content = MessageContent.Parse(raw, Definition.DataType, Definition.Delimited);
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or System.Xml.XmlException)
        {
            var error = $"Could not parse as {Definition.DataType}: {ex.Message}";
            var response = Definition.DataType == DataType.Hl7v2 ? Acknowledgement.CreateForUnparseable(AckCode.Reject, error) : error;
            await CompleteAsync(pending.Id, new SourceResult { Status = MessageStatus.Error, Error = error, Response = response }, started, storeContent, ct, pending.SourceMap).ConfigureAwait(false);
            SwitchboardTelemetry.Errored.Add(1, SwitchboardTelemetry.Channel(Definition.Id));
            return new ProcessResult(pending.Id, MessageStatus.Error, response, error);
        }

        var ctx = new MessageContext(Definition, pending.Id, content, maps) { ReceivedAt = pending.ReceivedAt };
        outcome?.Attach(ctx);
        var baseResult = new SourceResult { Status = MessageStatus.Received, Summary = content.Summary, CorrelationId = content.CorrelationId };
        SwitchboardTelemetry.Describe(span, content);

        FilterOutcome filter;
        var stage = SwitchboardTelemetry.StartStage(null);
        try
        {
            filter = _svc.Steps.Evaluate(Definition.Filter, ctx, log);
            if (filter.Accepted) _svc.Steps.Transform(Definition.Transformer, ctx, log);
            SwitchboardTelemetry.EndStage(stage, filter);
        }
        catch (Exception ex) when (ex is ScriptException or StepException or InvalidOperationException or FormatException or ArgumentException or RegexMatchTimeoutException)
        {
            SwitchboardTelemetry.FailStage(stage, ex.Message);
            var response = Respond(content, AckCode.Error, ex.Message, null);
            await CompleteAsync(pending.Id, baseResult with { Status = MessageStatus.Error, Error = ex.Message, Response = response, ChannelMap = maps.ChannelMap, Log = log.Entries },
                started, storeContent, ct, pending.SourceMap).ConfigureAwait(false);
            SwitchboardTelemetry.Errored.Add(1, SwitchboardTelemetry.Channel(Definition.Id));
            return new ProcessResult(pending.Id, MessageStatus.Error, response, ex.Message);
        }
        finally
        {
            stage?.Dispose(); // no-op when the stage already ended; covers exceptions the catch does not handle
        }

        baseResult = baseResult with { Metadata = ExtractMetadata(ctx) };
        if (!filter.Accepted)
        {
            SwitchboardTelemetry.Filtered.Add(1, SwitchboardTelemetry.Channel(Definition.Id));
            var response = Respond(content, AckCode.Accept, null, null);
            await CompleteAsync(pending.Id, baseResult with { Status = MessageStatus.Filtered, FilterReason = filter.Reason, Response = response, ChannelMap = maps.ChannelMap, Log = log.Entries },
                started, storeContent, ct, pending.SourceMap).ConfigureAwait(false);
            return new ProcessResult(pending.Id, MessageStatus.Filtered, response, null);
        }

        var transformed = ctx.Content.Serialize();
        var outcomes = new List<DestinationOutcome>(_destinations.Count);
        foreach (var destination in _destinations)
            outcomes.Add(await destination.ProcessAsync(ctx, log, ct).ConfigureAwait(false));

        var firstError = outcomes.FirstOrDefault(o => o.Status == MessageStatus.Error);
        var overall = firstError is not null ? MessageStatus.Error
            : outcomes.Any(o => o.Status == MessageStatus.Queued) ? MessageStatus.Queued
            : outcomes.Any(o => o.Status == MessageStatus.Sent) ? MessageStatus.Sent
            : outcomes.Count > 0 ? MessageStatus.Filtered
            : MessageStatus.Transformed;
        string? postResponse = null;
        string? postError = null;
        if (Definition.Postprocessor is { Length: > 0 } postprocessor)
        {
            try
            {
                postResponse = _svc.Scripts.RunPostprocessor(postprocessor, ctx, log);
            }
            catch (ScriptException ex)
            {
                postError = $"Postprocessor: {ex.Message}";
                _log.LogError("Message {Id}: {Error}", pending.Id, postError);
            }
        }

        var respondFrom = Definition.Source.RespondFrom switch
        {
            "postprocessor" => new DestinationOutcome("postprocessor", postError is null ? MessageStatus.Sent : MessageStatus.Error, postResponse, postError),
            { } name => outcomes.FirstOrDefault(o => o.Name == name),
            null => null,
        };
        var reply = Respond(ctx.Content, firstError is null ? AckCode.Accept : AckCode.Error, firstError?.Error is { } e ? $"{firstError.Name}: {e}" : null, respondFrom);

        await CompleteAsync(pending.Id, baseResult with
        {
            Status = MessageStatus.Transformed,
            Transformed = transformed,
            Response = reply,
            Error = postError,
            ChannelMap = maps.ChannelMap,
            Log = log.Entries,
        }, started, storeContent, ct, pending.SourceMap).ConfigureAwait(false);
        return new ProcessResult(pending.Id, overall, reply, firstError?.Error);
    }

    /// <summary>Evaluates the channel's metadata columns against the transformed message and its maps.</summary>
    private Dictionary<string, string>? ExtractMetadata(MessageContext ctx)
    {
        if (Definition.Metadata.Count == 0) return null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var column in Definition.Metadata)
        {
            var value = column.Field.Contains("${", StringComparison.Ordinal) ? Template.Render(column.Field, ctx) : Template.Resolve(column.Field, ctx);
            if (value.Length > 0) values[column.Name] = value.Length > 256 ? value[..256] : value;
        }
        return values;
    }

    /// <param name="sourceMap">Its batch id, when the message is a part of a split batch, goes into the metadata so the
    /// parts can be found together with meta.batchId.</param>
    private Task CompleteAsync(long id, SourceResult result, long started, bool storeContent, CancellationToken ct, IReadOnlyDictionary<string, object?>? sourceMap = null)
    {
        // a message recovered after a restart has its sourceMap read back from the store, where values are JSON
        if (sourceMap?.GetValueOrDefault(BatchSplitter.BatchIdKey) is { } value && Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) is { Length: > 0 } batchId)
        {
            var metadata = new Dictionary<string, string>(result.Metadata ?? new Dictionary<string, string>(), StringComparer.Ordinal);
            metadata.TryAdd(BatchSplitter.BatchIdKey, batchId);
            result = result with { Metadata = metadata };
        }
        return _svc.Store.CompleteSourceAsync(id, result with { ProcessingMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds }, storeContent, ct);
    }

    /// <summary>The response for the sender: a destination's response when <c>respondFrom</c> is set, otherwise an ACK
    /// for HL7, or a short status line for other data types.</summary>
    private string? Respond(MessageContent content, string code, string? error, DestinationOutcome? respondFrom)
    {
        if (Definition.Source.Response == ResponseMode.None) return null;
        if (respondFrom is not null)
            return respondFrom.Response ?? (content is Hl7Content h ? Acknowledgement.Create(h.Message, AckCode.Error, $"{respondFrom.Name} returned no response ({respondFrom.Status}).").ToString() : null);
        return content is Hl7Content hl7 ? Acknowledgement.Create(hl7.Message, code, error).ToString() : error ?? "OK";
    }

    private string AutoAck(string raw, string code, string? text) =>
        Definition.DataType == DataType.Hl7v2
            ? Hl7Message.TryParse(raw, out var m, out var parseError) ? Acknowledgement.Create(m!, code, text).ToString() : Acknowledgement.CreateForUnparseable(AckCode.Reject, parseError!)
            : "OK";

    internal MessageMaps NewMaps(IReadOnlyDictionary<string, object?>? sourceMap) => new(_svc.GlobalMap, _globalChannelMap, sourceMap);

    public async ValueTask DisposeAsync() => await StopInternalAsync().ConfigureAwait(false);
}

internal sealed record DestinationOutcome(string Name, MessageStatus Status, string? Response, string? Error);

/// <summary>One destination of a deployed channel: filter, transformer, connector and its ordered retry queue.</summary>
public sealed class DestinationRuntime : IAsyncDisposable
{
    private readonly ChannelRuntime _channel;
    private readonly IDestinationConnector? _connector;
    private readonly RuntimeServices _svc;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private Task? _worker;
    private long _sent;
    private long _errors;

    internal DestinationRuntime(ChannelRuntime channel, DestinationDefinition definition, int index, IDestinationConnector? connector, RuntimeServices svc, ILogger log)
    {
        _channel = channel;
        Definition = definition;
        Index = index;
        _connector = connector;
        _svc = svc;
        _log = log;
    }

    public DestinationDefinition Definition { get; }

    public int Index { get; }

    public string Endpoint => _connector?.Endpoint ?? "disabled";

    public string? LastError { get; private set; }

    public DateTimeOffset? LastErrorAt { get; private set; }

    public DateTimeOffset? LastSentAt { get; private set; }

    public long SentSinceStart => Interlocked.Read(ref _sent);

    public long ErrorsSinceStart => Interlocked.Read(ref _errors);

    private string ChannelId => _channel.Definition.Id;

    private DataType OutboundType => Definition.OutboundDataType ?? _channel.Definition.DataType;

    internal void StartWorker(CancellationToken ct)
    {
        if (_connector is not null) _worker = RunQueueAsync(ct);
    }

    internal async Task<DestinationOutcome> ProcessAsync(MessageContext source, ScriptLog log, CancellationToken ct)
    {
        var d = Definition;
        var record = new DestinationRecord { MessageId = source.MessageId, ChannelId = ChannelId, Index = Index, Name = d.Name, Status = MessageStatus.Received };
        var storeContent = _channel.Definition.Storage.StoreContent;
        if (_connector is null)
            return await SaveAsync(record with { Status = MessageStatus.Filtered, FilterReason = "Destination disabled" }, storeContent, ct).ConfigureAwait(false);

        var ctx = source.ForDestination(d.Name);
        var stage = SwitchboardTelemetry.StartStage(d.Name);
        try
        {
            var filter = _svc.Steps.Evaluate(d.Filter, ctx, log);
            if (filter.Accepted) _svc.Steps.Transform(d.Transformer, ctx, log);
            SwitchboardTelemetry.EndStage(stage, filter);
            if (!filter.Accepted)
                return await SaveAsync(record with { Status = MessageStatus.Filtered, FilterReason = filter.Reason }, storeContent, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ScriptException or StepException or InvalidOperationException or FormatException or ArgumentException or RegexMatchTimeoutException)
        {
            SwitchboardTelemetry.FailStage(stage, ex.Message);
            Interlocked.Increment(ref _errors);
            CountError();
            Fail(ex.Message);
            return await SaveAsync(record with { Status = MessageStatus.Error, Error = ex.Message }, storeContent, ct).ConfigureAwait(false);
        }
        finally
        {
            stage?.Dispose(); // no-op when the stage already ended; covers exceptions the catch does not handle
        }

        var encoded = ctx.Encoded;
        record = record with { Encoded = encoded, ChannelMap = source.Maps.ChannelMap };
        var queue = d.Queue;

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var mustQueue = queue.Mode == QueueMode.Always
                || (queue.Mode == QueueMode.OnFailure && await _svc.Store.QueueDepthAsync(ChannelId, d.Name, ct).ConfigureAwait(false) > 0);
            if (mustQueue)
            {
                var outcome = await SaveAsync(record with { Status = MessageStatus.Queued, NextAttemptAt = _svc.Time.GetUtcNow() }, true, ct).ConfigureAwait(false);
                _wake.Release();
                return outcome;
            }

            var result = await AttemptAsync(new OutboundMessage(encoded, ctx), log, attempt: 1, queued: false, origin: null, ct).ConfigureAwait(false);
            record = record with { Attempts = 1 };
            if (result.Success)
            {
                source.Maps.ResponseMap[d.Name] = result.Response;
                return await SaveAsync(Sent(record, result), storeContent, ct).ConfigureAwait(false);
            }

            Interlocked.Increment(ref _errors);
            Fail(result.Error);
            if (result.Retryable && queue.Mode == QueueMode.OnFailure && (queue.MaxRetries == 0 || queue.MaxRetries > 1))
            {
                _log.LogWarning("{Destination}: send failed, queued for retry: {Error}", d.Name, result.Error);
                var outcome = await SaveAsync(record with
                {
                    Status = MessageStatus.Queued,
                    Error = result.Error,
                    Response = result.Response,
                    NextAttemptAt = _svc.Time.GetUtcNow().AddSeconds(queue.RetryIntervalSeconds),
                }, true, ct).ConfigureAwait(false);
                _wake.Release();
                return outcome;
            }
            CountError();
            return await SaveAsync(record with { Status = MessageStatus.Error, Error = result.Error, Response = result.Response }, storeContent, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Delivers queued messages oldest first. The head of the queue blocks the rest until it is sent or
    /// fails permanently: for ADT and orders, delivering A08 before the A01 it updates is worse than waiting.</summary>
    private async Task RunQueueAsync(CancellationToken ct)
    {
        var retry = TimeSpan.FromSeconds(Math.Max(1, Definition.Queue.RetryIntervalSeconds));
        try
        {
            while (!ct.IsCancellationRequested)
            {
                DestinationRecord? head;
                try
                {
                    head = await _svc.Store.NextQueuedAsync(ChannelId, Definition.Name, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogError(ex, "{Destination}: could not read the queue", Definition.Name);
                    await Task.Delay(retry, _svc.Time, ct).ConfigureAwait(false);
                    continue;
                }

                if (head is null)
                {
                    await _wake.WaitAsync(retry, ct).ConfigureAwait(false);
                    continue;
                }
                var wait = (head.NextAttemptAt ?? DateTimeOffset.MinValue) - _svc.Time.GetUtcNow();
                if (wait > TimeSpan.Zero)
                {
                    await _wake.WaitAsync(wait < retry ? wait : retry, ct).ConfigureAwait(false);
                    continue;
                }
                await SendQueuedAsync(head, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task SendQueuedAsync(DestinationRecord head, CancellationToken ct)
    {
        MessageContent content;
        try
        {
            content = MessageContent.Parse(head.Encoded ?? "", OutboundType, _channel.Definition.Delimited);
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or System.Xml.XmlException)
        {
            content = new RawContent(head.Encoded ?? ""); // the destination emits a different format (tmp); send as text
            _log.LogDebug("{Destination}: queued content is not {Type} ({Error}); sending as text", Definition.Name, OutboundType, ex.Message);
        }
        var maps = _channel.NewMaps(null);
        foreach (var (k, v) in head.ChannelMap ?? new Dictionary<string, object?>()) maps.ChannelMap[k] = v;
        var ctx = new MessageContext(_channel.Definition, head.MessageId, content, maps) { DestinationName = Definition.Name };
        var origin = SwitchboardTelemetry.Source.HasListeners() ? await ReceivedUnderAsync(head.MessageId, ct).ConfigureAwait(false) : null;

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var attempts = head.Attempts + 1;
            var result = await AttemptAsync(new OutboundMessage(head.Encoded ?? "", ctx), new ScriptLog(), attempts, queued: true, origin, ct).ConfigureAwait(false);
            var storeContent = _channel.Definition.Storage.StoreContent;
            if (result.Success)
            {
                await SaveAsync(Sent(head with { Attempts = attempts }, result), storeContent, ct).ConfigureAwait(false);
                return;
            }
            Interlocked.Increment(ref _errors);
            Fail(result.Error);
            var max = Definition.Queue.MaxRetries;
            if (!result.Retryable || (max > 0 && attempts >= max))
            {
                _log.LogError("{Destination}: message {Id} failed after {Attempts} attempts: {Error}", Definition.Name, head.MessageId, attempts, result.Error);
                CountError();
                await SaveAsync(head with { Status = MessageStatus.Error, Attempts = attempts, Error = result.Error, Response = result.Response, NextAttemptAt = null }, storeContent, ct).ConfigureAwait(false);
                return;
            }
            await SaveAsync(head with
            {
                Attempts = attempts,
                Error = result.Error,
                Response = result.Response,
                NextAttemptAt = _svc.Time.GetUtcNow().AddSeconds(Definition.Queue.RetryIntervalSeconds),
            }, true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>One send attempt, traced and timed: the response transformer counts, since a response it rejects
    /// fails the attempt.</summary>
    private async Task<SendResult> AttemptAsync(OutboundMessage message, ScriptLog log, int attempt, bool queued, ActivityContext? origin, CancellationToken ct)
    {
        using var span = SwitchboardTelemetry.StartSend(Definition, ChannelId, message.Context.MessageId, attempt, queued, origin);
        var started = Stopwatch.GetTimestamp();
        var result = ApplyResponseTransformer(await SendSafelyAsync(message, ct).ConfigureAwait(false), message.Context, log);
        SwitchboardTelemetry.RecordSend(span, result, ChannelId, Definition.Name, Stopwatch.GetElapsedTime(started));
        return result;
    }

    /// <summary>The span a queued message was received under, read back from its sourceMap so the retry can link to it.</summary>
    private async Task<ActivityContext?> ReceivedUnderAsync(long messageId, CancellationToken ct)
    {
        try
        {
            return await _svc.Store.GetAsync(messageId, ct).ConfigureAwait(false) is { } message ? SwitchboardTelemetry.ContextFrom(message.SourceMap) : null;
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException)
        {
            _log.LogDebug("{Destination}: no trace link for message {Id}: {Error}", Definition.Name, messageId, ex.Message);
            return null; // the send matters more than the link
        }
    }

    /// <summary>A delivery that failed for good (not one that waits in the queue for another attempt).</summary>
    private void CountError() =>
        SwitchboardTelemetry.Errored.Add(1, SwitchboardTelemetry.Channel(ChannelId), SwitchboardTelemetry.Destination(Definition.Name));

    /// <summary>Connectors classify the failures they know about. Anything else (a driver bug, an exception type
    /// nobody expected) is treated as transient: the message waits in the queue and the error is visible, instead
    /// of escaping and failing the whole channel.</summary>
    private async Task<SendResult> SendSafelyAsync(OutboundMessage message, CancellationToken ct)
    {
        try
        {
            return await _connector!.SendAsync(message, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogError(ex, "{Destination}: unexpected error from the connector", Definition.Name);
            return SendResult.Transient($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Runs the response transformer on a successful send. A step that throws turns the send into a
    /// permanent failure: the receiver answered, but with something the channel cannot accept.</summary>
    private SendResult ApplyResponseTransformer(SendResult result, MessageContext ctx, ScriptLog log)
    {
        if (!result.Success || result.Response is null || Definition.ResponseTransformer.Count == 0) return result;
        MessageContent content;
        try
        {
            content = MessageContent.Parse(result.Response, OutboundType, _channel.Definition.Delimited);
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or System.Xml.XmlException)
        {
            content = new RawContent(result.Response);
        }
        var response = new MessageContext(_channel.Definition, ctx.MessageId, content, ctx.Maps) { ReceivedAt = ctx.ReceivedAt, DestinationName = Definition.Name };
        try
        {
            _svc.Steps.Transform(Definition.ResponseTransformer, response, log);
            return result with { Response = response.Encoded };
        }
        catch (Exception ex) when (ex is ScriptException or StepException or InvalidOperationException or FormatException or ArgumentException or RegexMatchTimeoutException)
        {
            return SendResult.Permanent($"Response transformer: {ex.Message}", result.Response);
        }
    }

    private void Fail(string? error)
    {
        LastError = error;
        LastErrorAt = _svc.Time.GetUtcNow();
    }

    private DestinationRecord Sent(DestinationRecord record, SendResult result)
    {
        Interlocked.Increment(ref _sent);
        SwitchboardTelemetry.Sent.Add(1, SwitchboardTelemetry.Channel(ChannelId), SwitchboardTelemetry.Destination(Definition.Name));
        LastSentAt = _svc.Time.GetUtcNow();
        return record with { Status = MessageStatus.Sent, Response = result.Response, Error = null, SentAt = LastSentAt, NextAttemptAt = null };
    }

    private async Task<DestinationOutcome> SaveAsync(DestinationRecord record, bool storeContent, CancellationToken ct)
    {
        await _svc.Store.SaveDestinationAsync(record with { UpdatedAt = _svc.Time.GetUtcNow() }, storeContent, ct).ConfigureAwait(false);
        return new DestinationOutcome(record.Name, record.Status, record.Response, record.Error);
    }

    /// <summary>Wakes the worker, e.g. after an operator asked to retry now.</summary>
    public void Nudge() => _wake.Release();

    public async ValueTask DisposeAsync()
    {
        if (_worker is not null)
        {
            try
            {
                await _worker.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
        if (_connector is not null) await _connector.DisposeAsync().ConfigureAwait(false);
    }
}
