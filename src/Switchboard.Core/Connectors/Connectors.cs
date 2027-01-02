using System.Diagnostics;
using Switchboard.Pipeline;
using Switchboard.Storage;

namespace Switchboard.Connectors;

/// <summary>A message as a source connector received it, with what the connector knows about where it came from.</summary>
public sealed record InboundMessage(string Content, IReadOnlyDictionary<string, object?> SourceMap)
{
    /// <summary>Trace context the sender passed along (a W3C <c>traceparent</c> header), when no ambient span already
    /// continues it.</summary>
    public ActivityContext? Parent { get; init; }

    /// <summary>Set by sources that shape their reply from how processing went (HTTP status and headers, SOAP faults);
    /// the channel fills it in before the handler returns.</summary>
    public InboundOutcome? Outcome { get; init; }

    /// <summary>Delivered by another channel (a channel destination or router.routeMessage) inside that channel's own
    /// processing. Such messages do not wait for a processing slot: the sending channel already holds one, and two
    /// channels routing to each other would otherwise wait on each other forever.</summary>
    public bool Routed { get; init; }

    /// <summary>A reprocess that replaces the stored results of this message instead of creating a new one.</summary>
    public long? OverwriteMessageId { get; init; }
}

/// <summary>How a received message fared. For a split batch it describes the first failed part, or else the last one.</summary>
public sealed class InboundOutcome
{
    private MessageContext? _context;

    public MessageStatus? Status { get; private set; }

    public string? Error { get; private set; }

    /// <summary>Expands ${...} placeholders against the processed message and its maps. Before the message was parsed
    /// (or with an immediate response) only ${env:NAME} is expanded.</summary>
    public string Render(string template) => _context is null ? Template.ResolveEnvironment(template) : Template.Render(template, _context);

    internal bool Settled => Status == MessageStatus.Error;

    internal void Attach(MessageContext context)
    {
        if (!Settled) _context = context;
    }

    internal void Record(MessageStatus status, string? error)
    {
        if (Settled) return;
        Status = status;
        Error = error;
    }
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
