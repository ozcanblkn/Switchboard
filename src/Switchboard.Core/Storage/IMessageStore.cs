namespace Switchboard.Storage;

public enum MessageStatus { Received, Filtered, Transformed, Sent, Queued, Error }

public sealed record NewMessage(string ChannelId, DateTimeOffset ReceivedAt, string Raw, IReadOnlyDictionary<string, object?> SourceMap, bool StoreContent);

/// <summary>Outcome of the source side: filter, transformer and the response returned to the sender.</summary>
public sealed record SourceResult
{
    public required MessageStatus Status { get; init; }
    public string? Summary { get; init; }
    public string? CorrelationId { get; init; }
    public string? Transformed { get; init; }
    public string? Response { get; init; }
    public string? Error { get; init; }
    public string? FilterReason { get; init; }
    public IReadOnlyDictionary<string, object?>? ChannelMap { get; init; }
    public IReadOnlyList<Scripting.ScriptLogEntry>? Log { get; init; }
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
    public double ProcessingMs { get; init; }
}

public sealed record DestinationRecord
{
    public required long MessageId { get; init; }
    public required string ChannelId { get; init; }
    public required int Index { get; init; }
    public required string Name { get; init; }
    public required MessageStatus Status { get; init; }
    public string? Encoded { get; init; }
    public string? Response { get; init; }
    public string? Error { get; init; }
    public string? FilterReason { get; init; }
    public int Attempts { get; init; }
    public DateTimeOffset? NextAttemptAt { get; init; }
    public DateTimeOffset? SentAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    /// <summary>Queued behind the destination before it in a chain: <see cref="Encoded"/> holds the channel's transformed
    /// message, and the destination's filter and transformer run once the earlier destination has been delivered.</summary>
    public bool WaitingForPrevious { get; init; }
    /// <summary>channelMap at the time the destination was queued, so a retry renders templates the same way.</summary>
    public IReadOnlyDictionary<string, object?>? ChannelMap { get; init; }
}

public sealed record PendingMessage(long Id, DateTimeOffset ReceivedAt, string Raw, IReadOnlyDictionary<string, object?> SourceMap);

public sealed record MessageSummary(long Id, string ChannelId, DateTimeOffset ReceivedAt, MessageStatus Status, string? Summary,
    string? CorrelationId, string? Error, double ProcessingMs, IReadOnlyList<DestinationSummary> Destinations,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record DestinationSummary(string Name, MessageStatus Status, int Attempts);

public sealed record MessageDetail(MessageSummary Message, string? Raw, string? Transformed, string? Response, string? FilterReason,
    IReadOnlyDictionary<string, object?> SourceMap, IReadOnlyDictionary<string, object?> ChannelMap,
    IReadOnlyList<Scripting.ScriptLogEntry> Log, IReadOnlyList<DestinationRecord> Destinations);

public sealed record MessageQuery
{
    public string? ChannelId { get; init; }
    public MessageStatus? Status { get; init; }
    /// <summary>Full-text search over raw and transformed content (names, MRNs, codes...).</summary>
    public string? Text { get; init; }
    public string? CorrelationId { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }
    /// <summary>Custom metadata columns that must match exactly, e.g. mrn = MRN100001.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
    /// <summary>Text in the error of the message or of one of its deliveries.</summary>
    public string? Error { get; init; }
    /// <summary>Only messages with a delivery record for this destination.</summary>
    public string? Destination { get; init; }
    /// <summary>Only messages with a delivery in this state (to <see cref="Destination"/> when it is set).</summary>
    public MessageStatus? DestinationStatus { get; init; }
    /// <summary>Which content <see cref="Text"/> is looked for in.</summary>
    public SearchContent ContentType { get; init; } = SearchContent.Any;
    /// <summary>Size of the received content in stored characters; with encryption at rest the encrypted form is counted.</summary>
    public int? MinSize { get; init; }
    public int? MaxSize { get; init; }
    /// <summary>Keyset paging: return messages with an id lower than this.</summary>
    public long? Before { get; init; }
    public int Limit { get; init; } = 50;
}

public sealed record MessagePage(IReadOnlyList<MessageSummary> Items, long? NextBefore);

/// <summary>
/// A channel's counts since its statistics were last reset (every stored message when they never were), with the
/// totals over every stored message in <see cref="Lifetime"/>. Queued is the live queue depth, so a reset leaves it.
/// </summary>
public sealed record ChannelStatistics(long Received, long Filtered, long Sent, long Queued, long Errored, DateTimeOffset? LastMessageAt)
{
    /// <summary>When the counts were last reset; null when they never were.</summary>
    public DateTimeOffset? ResetAt { get; init; }

    public StatisticsTotals Lifetime { get; init; } = new(Received, Filtered, Sent, Errored);
}

/// <summary>Counts over every stored message, whatever was reset. Pruned messages are no longer counted.</summary>
public sealed record StatisticsTotals(long Received, long Filtered, long Sent, long Errored);

/// <summary>A destination's counts since its last reset (its own or its channel's, whichever is later), with lifetime totals.</summary>
public sealed record DestinationStatistics(long Sent, long Filtered, long Queued, long Errored)
{
    public DateTimeOffset? ResetAt { get; init; }

    public DestinationTotals Lifetime { get; init; } = new(Sent, Filtered, Errored);
}

public sealed record DestinationTotals(long Sent, long Filtered, long Errored);

/// <summary>Messages received in one time bucket, for throughput charts.</summary>
public sealed record ThroughputBucket(DateTimeOffset Start, long Received, long Errored);

/// <summary>Errors recorded for a channel since a point in time: failed messages and failed deliveries.</summary>
public sealed record ErrorSummary(string ChannelId, long Count, string? LastError, long LastMessageId);

public sealed record EngineEvent(long Id, DateTimeOffset At, string Level, string? ChannelId, string Text);

/// <summary>Durable message store: every message, every stage, every destination attempt.</summary>
public interface IMessageStore
{
    Task InitializeAsync(CancellationToken ct);

    Task<long> InsertAsync(NewMessage message, CancellationToken ct);

    /// <summary>Messages stored but never processed (the engine stopped after acknowledging them on receipt).</summary>
    Task<IReadOnlyList<PendingMessage>> UnprocessedAsync(string channelId, CancellationToken ct);

    Task CompleteSourceAsync(long messageId, SourceResult result, bool storeContent, CancellationToken ct);

    /// <summary>Prepares a stored message to be processed again under its own id: the source results are cleared, the
    /// sourceMap replaced, and the records of the given destinations (by index; null for all) deleted.</summary>
    Task ResetForReprocessAsync(long messageId, IReadOnlyDictionary<string, object?> sourceMap, IReadOnlyCollection<int>? destinationIndexes, CancellationToken ct);

    /// <summary>Deletes messages with everything stored for them. Messages still being processed or with a queued
    /// delivery are kept, so a queue worker never loses the entry it is sending. Returns the ids deleted.</summary>
    Task<IReadOnlyList<long>> DeleteAsync(IReadOnlyCollection<long> messageIds, CancellationToken ct);

    Task SaveDestinationAsync(DestinationRecord destination, bool storeContent, CancellationToken ct);

    /// <summary>The oldest queued entry for a destination (strict FIFO). With <paramref name="rotate"/>, the entry due
    /// soonest instead, so one that failed and waits for its retry lets the others past.</summary>
    Task<DestinationRecord?> NextQueuedAsync(string channelId, string destination, bool rotate, CancellationToken ct);

    Task<int> QueueDepthAsync(string channelId, string destination, CancellationToken ct);

    /// <summary>Marks every queued entry of a destination as errored (operator action, e.g. a decommissioned receiver).</summary>
    Task<int> ClearQueueAsync(string channelId, string destination, string reason, CancellationToken ct);

    Task<MessagePage> SearchAsync(MessageQuery query, CancellationToken ct);

    Task<MessageDetail?> GetAsync(long messageId, CancellationToken ct);

    Task<IReadOnlyDictionary<string, ChannelStatistics>> StatisticsAsync(CancellationToken ct);

    Task<IReadOnlyDictionary<string, DestinationStatistics>> DestinationStatisticsAsync(string channelId, CancellationToken ct);

    /// <summary>
    /// Starts a channel's current counts afresh, or one destination's when <paramref name="destination"/> is set; a
    /// null <paramref name="channelId"/> resets every channel with stored messages. Messages are not touched: the store
    /// keeps a baseline (the last message id at the time), so lifetime totals stay and the reset survives a restart.
    /// </summary>
    Task ResetStatisticsAsync(string? channelId, string? destination, DateTimeOffset at, CancellationToken ct);

    /// <summary>Received and errored counts per bucket since a point in time, for one channel or all.</summary>
    Task<IReadOnlyList<ThroughputBucket>> ThroughputAsync(string? channelId, DateTimeOffset since, TimeSpan bucket, CancellationToken ct);

    /// <summary>Per channel: messages that failed on the source side or deliveries that failed, since a point in time.</summary>
    Task<IReadOnlyList<ErrorSummary>> ErrorsSinceAsync(DateTimeOffset since, CancellationToken ct);

    /// <summary>Deletes a channel's messages older than a point in time, except those with queued destinations and,
    /// with <paramref name="keepErrors"/>, those that failed. Returns how many were deleted.</summary>
    Task<int> PruneAsync(string channelId, DateTimeOffset olderThan, bool keepErrors, CancellationToken ct);

    /// <summary>Clears the content of a channel's messages older than a point in time (raw, transformed, responses,
    /// maps, logs, encoded payloads) and keeps their metadata. Messages with queued destinations are left alone.
    /// With <paramref name="keepErrors"/> failed messages keep their content too. Returns how many messages lost content.</summary>
    Task<int> PruneContentAsync(string channelId, DateTimeOffset olderThan, bool keepErrors, CancellationToken ct);

    /// <summary>False once a message has been pruned, so files kept beside the store can follow it.</summary>
    Task<bool> ExistsAsync(long messageId, CancellationToken ct);

    /// <summary>False once a message is gone or its content was cleared, so attachments can follow the content.</summary>
    Task<bool> HasContentAsync(long messageId, CancellationToken ct);

    /// <summary>Deletes engine events older than a point in time.</summary>
    Task<int> PruneEventsAsync(DateTimeOffset olderThan, CancellationToken ct);

    Task AddEventAsync(string level, string? channelId, string text, CancellationToken ct);

    Task<IReadOnlyList<EngineEvent>> EventsAsync(string? channelId, int limit, CancellationToken ct);
}

/// <summary>Where a text search looks: received and transformed content through the full-text index, or the
/// responses (the source's and every delivery's), which are matched as plain text and so not when encrypted at rest.</summary>
public enum SearchContent { Any, Raw, Transformed, Response }
