namespace Switchboard.Connectors;

/// <summary>What a source or destination is doing right now, as the dashboard shows it.</summary>
public enum ConnectorState { Idle, Listening, Connected, Receiving, Polling, Sending, WaitingForResponse, Queued, Error }

/// <summary>One line of a channel's connection log. It says who connected and when work started and ended, never what
/// a message contained: the log is shown to every console user and kept for troubleshooting, not auditing.</summary>
public sealed record ConnectionEvent(DateTimeOffset At, string Connector, string Kind, string? Peer = null, string? Detail = null);

/// <summary>The most recent connection events of one channel, newest first. Bounded so a busy channel costs a fixed
/// amount of memory; older events simply fall off.</summary>
public sealed class ConnectionLog
{
    public const int Capacity = 200;
    private readonly ConnectionEvent[] _ring = new ConnectionEvent[Capacity];
    private readonly Lock _lock = new();
    private int _next;
    private int _count;

    public void Add(ConnectionEvent e)
    {
        lock (_lock)
        {
            _ring[_next] = e;
            _next = (_next + 1) % Capacity;
            if (_count < Capacity) _count++;
        }
    }

    public IReadOnlyList<ConnectionEvent> Snapshot()
    {
        lock (_lock)
        {
            var list = new List<ConnectionEvent>(_count);
            for (var i = 1; i <= _count; i++) list.Add(_ring[(_next - i + Capacity) % Capacity]);
            return list;
        }
    }
}

/// <param name="Since">When the connector's own state last changed. A queue is read from the store when the status is
/// asked for, so it does not move this time.</param>
public sealed record ConnectorStatus(ConnectorState State, string Text, int Connections, DateTimeOffset Since, DateTimeOffset? LastActivityAt, string? Error);

/// <summary>Implemented by connectors that can tell more than the runtime sees from outside: connections opening and
/// closing, polls, or a send that is waiting for the receiver's answer. The runtime sets it before starting them.</summary>
public interface IReportsActivity
{
    ConnectorActivity? Activity { get; set; }
}

/// <summary>
/// The live state of one connector, kept in memory only. Connectors and the runtime report what happens; the state is
/// derived from counters rather than set directly, so two connections or overlapping sends cannot leave it wrong when
/// they finish in a different order than they started. Precedence, highest first: waiting for a response, sending,
/// receiving, polling, error, queued, connected, listening, idle.
/// </summary>
public sealed class ConnectorActivity(string connector, ConnectionLog log, TimeProvider time)
{
    private readonly Lock _lock = new();
    private bool _listening;
    private bool _polling;
    private int _connections;
    private int _receiving;
    private int _sending;
    private int _waiting;
    private string? _error;
    private ConnectorState _state = ConnectorState.Idle;
    private DateTimeOffset _since = time.GetUtcNow();
    private DateTimeOffset? _lastActivity;

    public string Connector => connector;

    public ConnectionLog Log => log;

    /// <summary>A listener opened (or closed) its port.</summary>
    public void Listening(bool open, string? detail = null) => Change(() =>
    {
        if (_listening == open) return null;
        _listening = open;
        if (!open) _connections = 0;
        return open ? Event("listening", detail: detail) : Event("closed");
    });

    public void Connected(string? peer) => Change(() =>
    {
        _connections++;
        _error = null;
        return Event("connected", peer);
    });

    public void Disconnected(string? peer, string? reason = null) => Change(() =>
    {
        if (_connections > 0) _connections--;
        return Event("disconnected", peer, reason);
    });

    /// <summary>A connection could not be made or the listener failed. The text is the network or file-system error,
    /// which callers must not build from message content.</summary>
    public void Failed(string error) => Change(() =>
    {
        _error = error;
        return Event("error", detail: error);
    });

    public void PollStarted() => Change(() =>
    {
        _polling = true;
        return Event("poll started");
    });

    public void PollFinished(int messages) => Change(() =>
    {
        _polling = false;
        _error = null;
        return Event("poll finished", detail: messages == 1 ? "1 message" : $"{messages} messages");
    });

    public void PollFailed(string error) => Change(() =>
    {
        _polling = false;
        _error = error;
        return Event("poll failed", detail: error);
    });

    /// <summary>A message is being received and processed; not logged, since every message would push the connection
    /// events out of the log.</summary>
    public void ReceiveStarted() => Change(() =>
    {
        _receiving++;
        return null;
    });

    public void ReceiveFinished() => Change(() =>
    {
        if (_receiving > 0) _receiving--;
        return null;
    });

    public void SendStarted() => Change(() =>
    {
        _sending++;
        return Event("send started");
    });

    /// <summary>The message went out and the connector is waiting for the receiver's answer (an ACK, a reply).</summary>
    public void WaitingForResponse() => Change(() =>
    {
        _waiting++;
        return null;
    });

    public void SendFinished(TimeSpan took) => Change(() =>
    {
        EndSend();
        _error = null;
        return Event("send finished", detail: $"{Math.Round(took.TotalMilliseconds)} ms");
    });

    /// <summary>The error text stays out of the log: a receiver's rejection can quote the message. The destination's
    /// last error, shown elsewhere to the same readers, carries it.</summary>
    public void SendFailed(bool retrying, string error) => Change(() =>
    {
        EndSend();
        _error = error;
        return Event("send failed", detail: retrying ? "will retry" : "will not retry");
    });

    /// <summary>The channel stopped or paused: nothing is open any more.</summary>
    public void Reset() => Change(() =>
    {
        var wasOpen = _listening || _connections > 0;
        _listening = _polling = false;
        _connections = _receiving = _sending = _waiting = 0;
        return wasOpen ? Event("closed") : null;
    });

    public ConnectorStatus Snapshot(int queued = 0)
    {
        lock (_lock)
        {
            // a queue outranks being merely connected or idle, but not active work or an error
            var state = queued > 0 && _state is ConnectorState.Idle or ConnectorState.Listening or ConnectorState.Connected ? ConnectorState.Queued : _state;
            return new ConnectorStatus(state, Describe(state, _connections, queued), _connections, _since, _lastActivity,
                state == ConnectorState.Error ? _error : null);
        }
    }

    public static string Describe(ConnectorState state, int connections, int queued) => state switch
    {
        ConnectorState.Connected => connections == 1 ? "Connected (1 connection)" : $"Connected ({connections} connections)",
        ConnectorState.WaitingForResponse => "Waiting for response",
        ConnectorState.Queued => $"Queued ({queued})",
        _ => state.ToString(),
    };

    private void EndSend()
    {
        if (_sending > 0) _sending--;
        if (_waiting > 0) _waiting--;
    }

    private ConnectionEvent Event(string kind, string? peer = null, string? detail = null) => new(time.GetUtcNow(), connector, kind, peer, detail);

    private void Change(Func<ConnectionEvent?> apply)
    {
        ConnectionEvent? e;
        lock (_lock)
        {
            e = apply();
            var now = time.GetUtcNow();
            _lastActivity = now;
            var state = Derive();
            if (state != _state)
            {
                _state = state;
                _since = now;
            }
        }
        if (e is not null) log.Add(e);
    }

    private ConnectorState Derive() =>
        _waiting > 0 ? ConnectorState.WaitingForResponse
        : _sending > 0 ? ConnectorState.Sending
        : _receiving > 0 ? ConnectorState.Receiving
        : _polling ? ConnectorState.Polling
        : _error is not null ? ConnectorState.Error
        : _connections > 0 ? ConnectorState.Connected
        : _listening ? ConnectorState.Listening
        : ConnectorState.Idle;
}

public static class ActivityReporting
{
    /// <summary>Runs one poll and reports it: started, then finished with the number of messages the channel took, or
    /// failed with the error, which is rethrown for the poller's own handling. A poll cut short by a stop is left to
    /// <see cref="ConnectorActivity.Reset"/>.</summary>
    public static async Task PollAsync(this ConnectorActivity? activity, MessageHandler handler, Func<MessageHandler, Task> poll)
    {
        if (activity is null)
        {
            await poll(handler).ConfigureAwait(false);
            return;
        }
        var count = 0;
        activity.PollStarted();
        try
        {
            await poll(async (message, ct) =>
            {
                var response = await handler(message, ct).ConfigureAwait(false);
                Interlocked.Increment(ref count);
                return response;
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity.PollFailed(ex.Message);
            throw;
        }
        activity.PollFinished(Volatile.Read(ref count));
    }
}
