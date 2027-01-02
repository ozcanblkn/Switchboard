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
    ConcurrentDictionary<string, object?> GlobalMap, ILoggerFactory LoggerFactory, TimeProvider Time,
    AttachmentStore? Attachments = null, ConfigurationMap? Configuration = null, GlobalScripts? GlobalScripts = null);

/// <summary>
/// A deployed channel: source connector, pipeline and one queue worker per destination.
/// <para>Processing order for a message: store raw → parse → source filter → source transformer → for each destination
/// in order: filter → transformer → send (inline, or via its queue) → build the sender's response → store results.</para>
/// <para>Ordering guarantee: per destination, messages are delivered in the order they were accepted. Once a destination
/// has anything queued, new messages join the queue instead of being sent inline, so a retry is never overtaken.</para>
/// <para>With the default of one processing thread, messages from the source are processed one at a time in the order
/// they arrive. More threads process several at once; each destination then still delivers in the order messages
/// reached it, which need not be the order they were received.</para>
/// </summary>
public sealed class ChannelRuntime : IAsyncDisposable
{
    private readonly RuntimeServices _svc;
    private readonly ILogger _log;
    private readonly ConcurrentDictionary<string, object?> _globalChannelMap = new();
    private readonly List<DestinationRuntime> _destinations = [];
    private readonly SemaphoreSlim _slots;
    private ISourceConnector? _source;
    private CancellationTokenSource? _cts;
    private Channel<PendingMessage>? _sourceQueue;
    private Task? _sourceQueueWorker;

    public ChannelRuntime(ChannelDefinition definition, RuntimeServices services)
    {
        Definition = definition;
        _svc = services;
        _log = services.LoggerFactory.CreateLogger($"Switchboard.Channel.{definition.Id}");
        _slots = new SemaphoreSlim(ProcessingThreads, ProcessingThreads);
        SourceActivity = new ConnectorActivity("source", ConnectionLog, services.Time);
    }

    public int ProcessingThreads => Math.Max(1, Definition.ProcessingThreads ?? 1);

    public ChannelDefinition Definition { get; }

    /// <summary>The channel's attachment handler. A dicom channel without one of its own still keeps the object out of
    /// the stored message.</summary>
    internal AttachmentSettings? AttachmentHandler =>
        Definition.Attachments ?? (Definition.DataType == DataType.Dicom ? DicomMetadata.AttachmentHandler : null);

    public ChannelState State { get; private set; } = ChannelState.Stopped;

    public string? LastError { get; private set; }

    public string SourceEndpoint => _source?.Endpoint ?? _svc.Connectors.DescribeSource(Definition.Source);

    public IReadOnlyList<DestinationRuntime> Destinations => _destinations;

    /// <summary>Connections, polls and sends of this deployment, newest first; never message content.</summary>
    public ConnectionLog ConnectionLog { get; } = new();

    /// <summary>What the source is doing right now.</summary>
    public ConnectorActivity SourceActivity { get; }

    public DateTimeOffset? StartedAt { get; private set; }

    /// <summary>Starts the channel. With <paramref name="paused"/> everything but the source starts, as for a channel
    /// whose initial state is paused; starting it again later opens the source.</summary>
    public async Task StartAsync(CancellationToken ct, bool paused = false)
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
            if (AttachmentHandler is not null && _svc.Attachments is null)
                throw new InvalidOperationException("The channel has an attachment handler, but this engine has no attachment store.");
            if (_svc.GlobalScripts?.Current.Deploy is { Length: > 0 } globalDeploy)
            {
                try
                {
                    _svc.Scripts.RunDeploy(globalDeploy, Definition, NewMaps(null), new ScriptLog());
                }
                catch (ScriptException ex)
                {
                    throw new ScriptException($"Global deploy script: {ex.Message}", ex.Line, ex);
                }
            }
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
                _sourceQueue = Channel.CreateUnbounded<PendingMessage>(new UnboundedChannelOptions { SingleReader = ProcessingThreads == 1 });
                _sourceQueueWorker = Task.WhenAll(Enumerable.Range(0, ProcessingThreads).Select(_ => DrainSourceQueue(_cts.Token)));
                // anything acknowledged but not processed before the last shutdown is picked up first
                foreach (var pending in await _svc.Store.UnprocessedAsync(Definition.Id, ct).ConfigureAwait(false))
                    _sourceQueue.Writer.TryWrite(pending);
            }

            if (!paused) await StartSourceAsync(ct).ConfigureAwait(false);
            State = paused ? ChannelState.Paused : ChannelState.Started;
            StartedAt = _svc.Time.GetUtcNow();
            LastError = null;
            await _svc.Store.AddEventAsync("info", Definition.Id, paused ? "Started paused" : $"Started ({SourceEndpoint})", ct).ConfigureAwait(false);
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
        SourceActivity.Reset();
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
        if (_svc.GlobalScripts?.Current.Undeploy is { Length: > 0 } globalUndeploy)
        {
            try
            {
                _svc.Scripts.RunDeploy(globalUndeploy, Definition, NewMaps(null), new ScriptLog());
            }
            catch (ScriptException ex)
            {
                _log.LogError("Global undeploy script failed: {Error}", ex.Message);
                await _svc.Store.AddEventAsync("error", Definition.Id, $"Global undeploy script failed: {ex.Message}", ct).ConfigureAwait(false);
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
        if (_source is IReportsActivity reporter) reporter.Activity = SourceActivity;
        await _source.StartAsync(HandleInboundAsync, _cts!.Token).ConfigureAwait(false);
    }

    private async Task StopInternalAsync()
    {
        if (_source is not null)
        {
            await _source.DisposeAsync().ConfigureAwait(false);
            SourceActivity.Reset();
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

        // With onReceive the message is only stored here and the queue workers take the slots. A whole batch holds
        // one slot, so its parts are not interleaved with other messages.
        var slot = !inbound.Routed && Definition.Source.Response != ResponseMode.OnReceive;
        if (slot) await _slots.WaitAsync(ct).ConfigureAwait(false);
        SourceActivity.ReceiveStarted();
        try
        {
            // a reprocessed message is one part already; splitting it again would turn an array element into its fields
            if (Definition.Source.Batch is { } batch && inbound.OverwriteMessageId is null && !inbound.SourceMap.ContainsKey("reprocessedFrom") && !inbound.SourceMap.ContainsKey(BatchSplitter.BatchIdKey))
                return await ReceiveBatchAsync(inbound, batch, ct).ConfigureAwait(false);
            return await ReceiveOneAsync(inbound, ct).ConfigureAwait(false);
        }
        finally
        {
            SourceActivity.ReceiveFinished();
            if (slot) _slots.Release();
        }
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
            : Definition.DataType == DataType.Hl7v2 ? Acknowledgement.GenerateForUnparseable(error, Definition.Source.Ack) : error;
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
            var (content, attachments) = ExtractAttachments(inbound.Content);
            long id;
            if (inbound.OverwriteMessageId is { } overwrite)
            {
                // the message keeps its id, raw content and attachments; the results of the destinations it runs
                // through again are replaced, the others keep what they recorded the first time
                var only = ReprocessSelection(sourceMap);
                var indexes = only is null ? null : Definition.Destinations.Select((d, i) => (d, i)).Where(x => only.Contains(x.d.Name)).Select(x => x.i).ToList();
                await _svc.Store.ResetForReprocessAsync(overwrite, sourceMap, indexes, ct).ConfigureAwait(false);
                id = overwrite;
                receivedAt = (await _svc.Store.GetAsync(id, ct).ConfigureAwait(false))?.Message.ReceivedAt ?? receivedAt;
            }
            else
            {
                id = await _svc.Store.InsertAsync(new NewMessage(Definition.Id, receivedAt, content, sourceMap,
                    Definition.Storage.StoreContent || Definition.Source.Response == ResponseMode.OnReceive), ct).ConfigureAwait(false);
            }
            SwitchboardTelemetry.Received.Add(1, SwitchboardTelemetry.Channel(Definition.Id));
            span?.SetTag(SwitchboardTelemetry.Tags.MessageId, id);
            await SaveAttachmentsAsync(id, receivedAt, content, attachments, sourceMap, ct).ConfigureAwait(false);

            if (Definition.Source.Response == ResponseMode.OnReceive && _sourceQueue is not null)
            {
                // durable first, then acknowledge: the message is in the store, so a crash after the ACK loses nothing
                _sourceQueue.Writer.TryWrite(new PendingMessage(id, receivedAt, content, sourceMap));
                span?.SetTag(SwitchboardTelemetry.Tags.Status, "received");
                inbound.Outcome?.Record(MessageStatus.Received, null);
                return new ProcessResult(id, MessageStatus.Received, AutoAck(inbound.Content, AckCode.Accept, null), null);
            }

            var result = await ProcessAsync(new PendingMessage(id, receivedAt, content, sourceMap), span, ct, inbound.Outcome).ConfigureAwait(false);
            inbound.Outcome?.Record(result.Status, result.Error);
            return Definition.Source.Response == ResponseMode.None ? result with { Response = null } : result;
        }
        catch (Exception ex) when (span is not null)
        {
            span.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    /// <summary>Applies the attachment handler before the message is stored. A channel that keeps no content has no
    /// use for extraction, and a handler that fails leaves the message whole rather than losing it.</summary>
    private (string Content, IReadOnlyList<ExtractedAttachment> Attachments) ExtractAttachments(string content)
    {
        if (AttachmentHandler is not { } handler || _svc.Attachments is null || !Definition.Storage.StoreContent) return (content, []);
        try
        {
            return Attachments.Extract(content, handler);
        }
        catch (Exception ex) when (ex is RegexMatchTimeoutException or ArgumentException or InvalidOperationException)
        {
            _log.LogWarning("Attachment handler failed, the message is stored whole: {Error}", ex.Message);
            return (content, []);
        }
    }

    /// <summary>Stores what the handler extracted. A reprocessed message still carries the tokens of the original, so
    /// it gets its own copy of those attachments.</summary>
    private async Task SaveAttachmentsAsync(long id, DateTimeOffset receivedAt, string content, IReadOnlyList<ExtractedAttachment> extracted,
        IReadOnlyDictionary<string, object?> sourceMap, CancellationToken ct)
    {
        if (_svc.Attachments is not { } store || AttachmentHandler is null) return;
        if (extracted.Count > 0) await store.SaveAsync(Definition.Id, id, receivedAt, extracted, ct).ConfigureAwait(false);
        if (Attachments.HasTokens(content) && sourceMap.GetValueOrDefault("reprocessedFrom") is { } from
            && long.TryParse(Convert.ToString(from, System.Globalization.CultureInfo.InvariantCulture), out var original))
            await store.CopyAsync(Definition.Id, original, id, receivedAt, content, ct).ConfigureAwait(false);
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
        var global = _svc.GlobalScripts?.Current;
        foreach (var (preprocessor, label) in new[] { (global?.Preprocessor, "Global preprocessor"), (Definition.Preprocessor, "Preprocessor") })
        {
            if (preprocessor is not { Length: > 0 }) continue;
            try
            {
                raw = _svc.Scripts.RunPreprocessor(preprocessor, Definition, maps, raw, log);
            }
            catch (ScriptException ex)
            {
                var error = $"{label}: {ex.Message}";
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
            var response = Definition.DataType == DataType.Hl7v2 ? Acknowledgement.GenerateForUnparseable(error, Definition.Source.Ack) : error;
            await CompleteAsync(pending.Id, new SourceResult { Status = MessageStatus.Error, Error = error, Response = response }, started, storeContent, ct, pending.SourceMap).ConfigureAwait(false);
            SwitchboardTelemetry.Errored.Add(1, SwitchboardTelemetry.Channel(Definition.Id));
            return new ProcessResult(pending.Id, MessageStatus.Error, response, error);
        }

        if (Definition.Hl7Validation is { } rules && content is Hl7Content parsed && Hl7Validator.Check(raw, parsed.Message, rules) is { Count: > 0 } violations)
        {
            // no filter, step or destination sees a message that failed validation; respondFrom has nothing to answer with
            var error = "HL7 validation failed: " + string.Join("; ", violations) + ".";
            var code = rules.RejectWith == AckCode.Error ? AckCode.Error : AckCode.Reject;
            var response = Definition.Source.Response == ResponseMode.None ? null : Acknowledgement.Generate(parsed.Message, code, error, Definition.Source.Ack);
            await CompleteAsync(pending.Id, new SourceResult { Status = MessageStatus.Error, Error = error, Response = response, Summary = content.Summary, CorrelationId = content.CorrelationId, Log = log.Entries },
                started, storeContent, ct, pending.SourceMap).ConfigureAwait(false);
            SwitchboardTelemetry.Errored.Add(1, SwitchboardTelemetry.Channel(Definition.Id));
            return new ProcessResult(pending.Id, MessageStatus.Error, response, error);
        }

        var ctx = new MessageContext(Definition, pending.Id, content, maps)
        {
            ReceivedAt = pending.ReceivedAt,
            DestinationSet = new DestinationSet(Definition.Destinations.Select(d => d.Name), ReprocessSelection(pending.SourceMap)),
        };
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
        var outcomes = await ProcessDestinationsAsync(ctx, transformed, log, ct).ConfigureAwait(false);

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
        if (global?.Postprocessor is { Length: > 0 } globalPostprocessor)
        {
            try
            {
                // the channel's own reply comes first; the global one answers for channels that return nothing
                postResponse ??= _svc.Scripts.RunPostprocessor(globalPostprocessor, ctx, log);
            }
            catch (ScriptException ex)
            {
                postError ??= $"Global postprocessor: {ex.Message}";
                _log.LogError("Message {Id}: global postprocessor: {Error}", pending.Id, ex.Message);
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

    /// <summary>
    /// Runs the destinations in order, each seeing the responses of those before it in <c>responseMap</c>. One with
    /// <c>waitForPrevious</c> also waits when the destination before it is queued: it goes into its own queue and runs
    /// once that one has been delivered or has given up, whatever the outcome. A disabled
    /// destination is passed over: the one after it waits for the one before it.
    /// </summary>
    private async Task<List<DestinationOutcome>> ProcessDestinationsAsync(MessageContext ctx, string transformed, ScriptLog log, CancellationToken ct)
    {
        var outcomes = new List<DestinationOutcome>(_destinations.Count);
        var previousQueued = false;
        var set = ctx.DestinationSet;
        var overwrite = ctx.Maps.SourceMap.ContainsKey(ReprocessOverwriteKey);
        foreach (var destination in _destinations)
        {
            if (set is not null && !set.Contains(destination.Definition.Name))
            {
                // an overwrite leaves what the unselected destinations recorded the first time
                if (set.Preselected && overwrite) continue;
                outcomes.Add(await destination.SkipAsync(ctx.MessageId, set.Preselected ? "Not selected for reprocessing" : "Removed from the destination set", ct).ConfigureAwait(false));
                continue;
            }
            var outcome = destination.Definition.WaitForPrevious && previousQueued && !destination.Disabled
                ? await destination.WaitAsync(ctx, transformed, ct).ConfigureAwait(false)
                : await destination.ProcessAsync(ctx, log, ct).ConfigureAwait(false);
            outcomes.Add(outcome);
            if (!destination.Disabled) previousQueued = outcome.Status == MessageStatus.Queued;
        }
        return outcomes;
    }

    /// <summary>Wakes the destination after <paramref name="index"/> when it waits for it, so a chain moves on as soon
    /// as a queued link is delivered or gives up.</summary>
    internal void NudgeAfter(int index)
    {
        if (index + 1 < _destinations.Count && _destinations[index + 1].Definition.WaitForPrevious) _destinations[index + 1].Nudge();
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
            return respondFrom.Response ?? (content is Hl7Content h ? Acknowledgement.Generate(h.Message, AckCode.Error, $"{respondFrom.Name} returned no response ({respondFrom.Status}).", Definition.Source.Ack) : null);
        return content is Hl7Content hl7 ? Acknowledgement.Generate(hl7.Message, code, error, Definition.Source.Ack) : error ?? "OK";
    }

    private string? AutoAck(string raw, string code, string? text) =>
        Definition.DataType == DataType.Hl7v2
            ? Hl7Message.TryParse(raw, out var m, out var parseError) ? Acknowledgement.Generate(m!, code, text, Definition.Source.Ack) : Acknowledgement.GenerateForUnparseable(parseError!, Definition.Source.Ack)
            : "OK";

    /// <summary>sourceMap key of a reprocess limited to some destinations: their names. It travels in the sourceMap so a
    /// message acknowledged on receipt and processed later, even after a restart, still goes only to those.</summary>
    public const string ReprocessDestinationsKey = "reprocessDestinations";

    /// <summary>sourceMap key set when a reprocess replaces the message's earlier results.</summary>
    public const string ReprocessOverwriteKey = "reprocessOverwrite";

    /// <summary>The destinations a reprocess was limited to, or null for all. Read back from the store the list is JSON text.</summary>
    internal static IReadOnlyList<string>? ReprocessSelection(IReadOnlyDictionary<string, object?> sourceMap) =>
        sourceMap.GetValueOrDefault(ReprocessDestinationsKey) switch
        {
            IEnumerable<string> names => [.. names],
            string json when json.StartsWith('[') => System.Text.Json.JsonSerializer.Deserialize<string[]>(json) ?? [],
            _ => null,
        };

    internal MessageMaps NewMaps(IReadOnlyDictionary<string, object?>? sourceMap) =>
        new(_svc.GlobalMap, _globalChannelMap, sourceMap) { Configuration = _svc.Configuration };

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
        Activity = new ConnectorActivity(definition.Name, channel.ConnectionLog, svc.Time);
        if (connector is IReportsActivity reporter) reporter.Activity = Activity;
    }

    /// <summary>What the destination is doing right now.</summary>
    public ConnectorActivity Activity { get; }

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

    /// <summary>A disabled destination records every message as filtered and never sends.</summary>
    internal bool Disabled => _connector is null;

    internal void StartWorker(CancellationToken ct)
    {
        if (_connector is not null) _worker = RunQueueAsync(ct);
    }

    internal async Task<DestinationOutcome> ProcessAsync(MessageContext source, ScriptLog log, CancellationToken ct)
    {
        var d = Definition;
        var record = NewRecord(source.MessageId);
        var storeContent = _channel.Definition.Storage.StoreContent;
        if (_connector is null)
            return await SaveAsync(record with { Status = MessageStatus.Filtered, FilterReason = "Destination disabled" }, storeContent, ct).ConfigureAwait(false);

        var ctx = source.ForDestination(d.Name);
        if (RunSteps(ctx, log) is { } rejected)
            return await SaveAsync(record with { Status = rejected.Status, FilterReason = rejected.FilterReason, Error = rejected.Error }, storeContent, ct).ConfigureAwait(false);

        var encoded = ctx.Encoded;
        record = record with { Encoded = encoded, ChannelMap = source.Maps.ChannelMap };
        var queue = d.Queue;

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // a chained destination can hold waiting messages whatever its queue mode; those must not be overtaken either
            var mustQueue = queue.Mode == QueueMode.Always
                || ((queue.Mode == QueueMode.OnFailure || d.WaitForPrevious) && await _svc.Store.QueueDepthAsync(ChannelId, d.Name, ct).ConfigureAwait(false) > 0);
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

    /// <summary>The destination before this one in its chain is queued: this one joins its own queue with the channel's
    /// transformed message, and runs its filter and transformer once the earlier destination has finished.</summary>
    internal async Task<DestinationOutcome> WaitAsync(MessageContext source, string transformed, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var outcome = await SaveAsync(NewRecord(source.MessageId) with
            {
                Status = MessageStatus.Queued,
                Encoded = transformed,
                ChannelMap = source.Maps.ChannelMap,
                WaitingForPrevious = true,
                NextAttemptAt = _svc.Time.GetUtcNow(),
            }, true, ct).ConfigureAwait(false);
            _wake.Release();
            return outcome;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Records the destination as filtered without running anything: the source took it out of the message's
    /// destination set, or a reprocess left it out.</summary>
    internal Task<DestinationOutcome> SkipAsync(long messageId, string reason, CancellationToken ct) =>
        SaveAsync(NewRecord(messageId) with { Status = MessageStatus.Filtered, FilterReason = reason }, _channel.Definition.Storage.StoreContent, ct);

    private DestinationRecord NewRecord(long messageId) =>
        new() { MessageId = messageId, ChannelId = ChannelId, Index = Index, Name = Definition.Name, Status = MessageStatus.Received };

    /// <summary>Filter and transformer. Returns the record fields for a message that goes no further, or null to send.</summary>
    private DestinationRecord? RunSteps(MessageContext ctx, ScriptLog log)
    {
        var d = Definition;
        var stage = SwitchboardTelemetry.StartStage(d.Name);
        try
        {
            var filter = _svc.Steps.Evaluate(d.Filter, ctx, log);
            if (filter.Accepted) _svc.Steps.Transform(d.Transformer, ctx, log);
            SwitchboardTelemetry.EndStage(stage, filter);
            return filter.Accepted ? null : NewRecord(ctx.MessageId) with { Status = MessageStatus.Filtered, FilterReason = filter.Reason };
        }
        catch (Exception ex) when (ex is ScriptException or StepException or InvalidOperationException or FormatException or ArgumentException or RegexMatchTimeoutException)
        {
            SwitchboardTelemetry.FailStage(stage, ex.Message);
            Interlocked.Increment(ref _errors);
            CountError();
            Fail(ex.Message);
            return NewRecord(ctx.MessageId) with { Status = MessageStatus.Error, Error = ex.Message };
        }
        finally
        {
            stage?.Dispose(); // no-op when the stage already ended; covers exceptions the catch does not handle
        }
    }

    /// <summary>Delivers queued messages oldest first. The head of the queue blocks the rest until it is sent or
    /// fails permanently: for ADT and orders, delivering A08 before the A01 it updates is worse than waiting. With
    /// <c>queue.rotate</c> the entry due soonest goes next, so a failing message waits for its retry behind the rest.</summary>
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
                    head = await _svc.Store.NextQueuedAsync(ChannelId, Definition.Name, Definition.Queue.Rotate, ct).ConfigureAwait(false);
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
                // the head waits for the destination before it: nothing behind it may go first
                if (!await SendQueuedAsync(head, ct).ConfigureAwait(false)) await _wake.WaitAsync(retry, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Sends the head of the queue. Returns false when it waits for the destination before it in a chain.</summary>
    private async Task<bool> SendQueuedAsync(DestinationRecord head, CancellationToken ct)
    {
        MessageContext ctx;
        var storeContent = _channel.Definition.Storage.StoreContent;
        if (head.WaitingForPrevious)
        {
            var (ready, prepared, context) = await PrepareWaitingAsync(head, ct).ConfigureAwait(false);
            if (!ready) return false;
            if (prepared is null || context is null) return true;
            (head, ctx) = (prepared, context);
        }
        else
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
            ctx = new MessageContext(_channel.Definition, head.MessageId, content, maps) { DestinationName = Definition.Name };
        }
        var origin = SwitchboardTelemetry.Source.HasListeners() ? await ReceivedUnderAsync(head.MessageId, ct).ConfigureAwait(false) : null;

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var attempts = head.Attempts + 1;
            var result = await AttemptAsync(new OutboundMessage(head.Encoded ?? "", ctx), new ScriptLog(), attempts, queued: true, origin, ct).ConfigureAwait(false);
            if (result.Success)
            {
                await SaveAsync(Sent(head with { Attempts = attempts }, result), storeContent, ct).ConfigureAwait(false);
                _channel.NudgeAfter(Index);
                return true;
            }
            Interlocked.Increment(ref _errors);
            Fail(result.Error);
            var max = Definition.Queue.MaxRetries;
            // a destination that never queues is only here because it waited in a chain: it gets one attempt
            if (!result.Retryable || (max > 0 && attempts >= max) || Definition.Queue.Mode == QueueMode.Never)
            {
                _log.LogError("{Destination}: message {Id} failed after {Attempts} attempts: {Error}", Definition.Name, head.MessageId, attempts, result.Error);
                CountError();
                await SaveAsync(head with { Status = MessageStatus.Error, Attempts = attempts, Error = result.Error, Response = result.Response, NextAttemptAt = null }, storeContent, ct).ConfigureAwait(false);
                _channel.NudgeAfter(Index);
                return true;
            }
            await SaveAsync(head with
            {
                Attempts = attempts,
                Error = result.Error,
                Response = result.Response,
                NextAttemptAt = _svc.Time.GetUtcNow().AddSeconds(Definition.Queue.RetryIntervalSeconds),
            }, true, ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// For a head waiting in a chain: while the destination before it is still queued it is not ready. Once that one
    /// has been delivered or has given up, the filter and transformer run, with the responses of the earlier destinations
    /// that were sent in <c>responseMap</c>, and the head comes back ready to send (or null when it was filtered or failed).
    /// </summary>
    private async Task<(bool Ready, DestinationRecord? Head, MessageContext? Context)> PrepareWaitingAsync(DestinationRecord head, CancellationToken ct)
    {
        var storeContent = _channel.Definition.Storage.StoreContent;
        var message = await _svc.Store.GetAsync(head.MessageId, ct).ConfigureAwait(false);
        var previous = message?.Destinations.Where(x => x.Index < Index).OrderByDescending(x => x.Index)
            .FirstOrDefault(x => _channel.Destinations.ElementAtOrDefault(x.Index)?.Disabled != true);
        if (previous?.Status == MessageStatus.Queued) return (false, null, null);
        if (message is null)
        {
            await SaveAsync(head with { Status = MessageStatus.Error, Error = "The message is no longer in the store.", WaitingForPrevious = false, NextAttemptAt = null },
                storeContent, ct).ConfigureAwait(false);
            _channel.NudgeAfter(Index);
            return (true, null, null);
        }

        MessageContent content;
        try
        {
            content = MessageContent.Parse(head.Encoded ?? "", _channel.Definition.DataType, _channel.Definition.Delimited);
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or System.Xml.XmlException)
        {
            content = new RawContent(head.Encoded ?? "");
        }
        var maps = _channel.NewMaps(message.SourceMap);
        foreach (var (k, v) in head.ChannelMap ?? new Dictionary<string, object?>()) maps.ChannelMap[k] = v;
        foreach (var earlier in message.Destinations.Where(x => x.Index < Index && x.Status == MessageStatus.Sent)) maps.ResponseMap[earlier.Name] = earlier.Response;
        var ctx = new MessageContext(_channel.Definition, head.MessageId, content, maps) { ReceivedAt = message.Message.ReceivedAt, DestinationName = Definition.Name };

        if (RunSteps(ctx, new ScriptLog()) is { } rejected)
        {
            await SaveAsync(head with { Status = rejected.Status, FilterReason = rejected.FilterReason, Error = rejected.Error, Encoded = null, WaitingForPrevious = false, NextAttemptAt = null },
                storeContent, ct).ConfigureAwait(false);
            _channel.NudgeAfter(Index);
            return (true, null, null);
        }
        return (true, head with { Encoded = ctx.Encoded, ChannelMap = maps.ChannelMap, WaitingForPrevious = false }, ctx);
    }

    /// <summary>One send attempt, traced and timed: the response transformer counts, since a response it rejects
    /// fails the attempt.</summary>
    private async Task<SendResult> AttemptAsync(OutboundMessage message, ScriptLog log, int attempt, bool queued, ActivityContext? origin, CancellationToken ct)
    {
        using var span = SwitchboardTelemetry.StartSend(Definition, ChannelId, message.Context.MessageId, attempt, queued, origin);
        var started = Stopwatch.GetTimestamp();
        SendResult result;
        try
        {
            result = ApplyResponseTransformer(await SendSafelyAsync(await ReattachAsync(message, ct).ConfigureAwait(false), ct).ConfigureAwait(false), message.Context, log);
        }
        catch (AttachmentMissingException ex)
        {
            result = SendResult.Permanent(ex.Message);
        }
        catch (Exception ex) when (ex is ContentDecryptionException or IOException or UnauthorizedAccessException)
        {
            result = SendResult.Transient($"Attachments: {ex.Message}"); // a missing key or a locked file can be fixed
        }
        SwitchboardTelemetry.RecordSend(span, result, ChannelId, Definition.Name, Stopwatch.GetElapsedTime(started));
        return result;
    }

    /// <summary>Puts extracted attachments back into the outbound text, or strips their tokens when the destination
    /// leaves them out. The stored and queued content keeps the tokens.</summary>
    private async Task<OutboundMessage> ReattachAsync(OutboundMessage message, CancellationToken ct)
    {
        if (_channel.AttachmentHandler is null || _svc.Attachments is not { } store || !Attachments.HasTokens(message.Content)) return message;
        var include = Definition.Reattach != false;
        var found = include
            ? await store.ReadAllAsync(ChannelId, message.Context.MessageId, message.Content, ct).ConfigureAwait(false)
            : new Dictionary<string, ExtractedAttachment>();
        return message with { Content = Attachments.Reinsert(message.Content, id => found.GetValueOrDefault(id), include) };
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
        var started = _svc.Time.GetTimestamp();
        Activity.SendStarted();
        SendResult result;
        try
        {
            result = await _connector!.SendAsync(message, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Activity.SendFailed(retrying: true, "Stopped while sending.");
            throw;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "{Destination}: unexpected error from the connector", Definition.Name);
            result = SendResult.Transient($"{ex.GetType().Name}: {ex.Message}");
        }
        if (result.Success) Activity.SendFinished(_svc.Time.GetElapsedTime(started));
        else Activity.SendFailed(result.Retryable, result.Error ?? "Failed.");
        return result;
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
