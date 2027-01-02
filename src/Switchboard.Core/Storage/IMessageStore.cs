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
    /// <summary>Keyset paging: return messages with an id lower than this.</summary>
    public long? Before { get; init; }
    public int Limit { get; init; } = 50;
}

public sealed record MessagePage(IReadOnlyList<MessageSummary> Items, long? NextBefore);

public sealed record ChannelStatistics(long Received, long Filtered, long Sent, long Queued, long Errored, DateTimeOffset? LastMessageAt);

public sealed record DestinationStatistics(long Sent, long Filtered, long Queued, long Errored);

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

    Task SaveDestinationAsync(DestinationRecord destination, bool storeContent, CancellationToken ct);

    /// <summary>The oldest queued entry for a destination (strict FIFO), if it is due.</summary>
    Task<DestinationRecord?> NextQueuedAsync(string channelId, string destination, CancellationToken ct);

    Task<int> QueueDepthAsync(string channelId, string destination, CancellationToken ct);

    /// <summary>Marks every queued entry of a destination as errored (operator action, e.g. a decommissioned receiver).</summary>
    Task<int> ClearQueueAsync(string channelId, string destination, string reason, CancellationToken ct);

    Task<MessagePage> SearchAsync(MessageQuery query, CancellationToken ct);

    Task<MessageDetail?> GetAsync(long messageId, CancellationToken ct);

    Task<IReadOnlyDictionary<string, ChannelStatistics>> StatisticsAsync(CancellationToken ct);

    Task<IReadOnlyDictionary<string, DestinationStatistics>> DestinationStatisticsAsync(string channelId, CancellationToken ct);

    /// <summary>Received and errored counts per bucket since a point in time, for one channel or all.</summary>
    Task<IReadOnlyList<ThroughputBucket>> ThroughputAsync(string? channelId, DateTimeOffset since, TimeSpan bucket, CancellationToken ct);

    /// <summary>Per channel: messages that failed on the source side or deliveries that failed, since a point in time.</summary>
    Task<IReadOnlyList<ErrorSummary>> ErrorsSinceAsync(DateTimeOffset since, CancellationToken ct);

    Task<int> PruneAsync(string channelId, DateTimeOffset olderThan, CancellationToken ct);

    /// <summary>False once a message has been pruned, so files kept beside the store can follow it.</summary>
    Task<bool> ExistsAsync(long messageId, CancellationToken ct);

    /// <summary>Deletes engine events older than a point in time.</summary>
    Task<int> PruneEventsAsync(DateTimeOffset olderThan, CancellationToken ct);

    Task AddEventAsync(string level, string? channelId, string text, CancellationToken ct);

    Task<IReadOnlyList<EngineEvent>> EventsAsync(string? channelId, int limit, CancellationToken ct);
}
