using System.Diagnostics;
using Switchboard.Pipeline;

namespace Switchboard.Connectors;

/// <summary>A message as a source connector received it, with what the connector knows about where it came from.</summary>
public sealed record InboundMessage(string Content, IReadOnlyDictionary<string, object?> SourceMap)
{
    /// <summary>Trace context the sender passed along (a W3C <c>traceparent</c> header), when no ambient span already
    /// continues it.</summary>
    public ActivityContext? Parent { get; init; }
}

/// <summary>Called by a source for each message; returns the response to hand back to the sender (or null).</summary>
public delegate Task<string?> MessageHandler(InboundMessage message, CancellationToken ct);

public interface ISourceConnector : IAsyncDisposable
{
    /// <summary>Human-readable endpoint, e.g. "MLLP 0.0.0.0:6661".</summary>
    string Endpoint { get; }

    Task StartAsync(MessageHandler handler, CancellationToken ct);

    Task StopAsync(CancellationToken ct);
}

public sealed record OutboundMessage(string Content, MessageContext Context);

/// <summary>Result of one send attempt. <see cref="Retryable"/> separates "try again later" (receiver down, AE, 503)
/// from "this will never work" (AR, 400), which must not block the queue forever.</summary>
public sealed record SendResult(bool Success, string? Response, string? Error, bool Retryable)
{
    public static SendResult Ok(string? response) => new(true, response, null, false);
    public static SendResult Transient(string error, string? response = null) => new(false, response, error, true);
    public static SendResult Permanent(string error, string? response = null) => new(false, response, error, false);
}

public interface IDestinationConnector : IAsyncDisposable
{
    string Endpoint { get; }

    Task<SendResult> SendAsync(OutboundMessage message, CancellationToken ct);
}
