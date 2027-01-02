using System.Globalization;
using System.Text;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Switchboard.Pipeline;

namespace Switchboard.Server.Api;

/// <summary>Prometheus text exposition. Counters come from the store, so they survive restarts.</summary>
public static class Metrics
{
    public static void MapMetrics(this IEndpointRouteBuilder app) =>
        app.MapGet("/metrics", async (ChannelEngine engine, CancellationToken ct) =>
        {
            var stats = await engine.Store.StatisticsAsync(ct);
            var channels = await engine.StatusAsync(ct);
            var sb = new StringBuilder();
            void Family(string name, string type, string help)
            {
                sb.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
                sb.Append("# TYPE ").Append(name).Append(' ').Append(type).Append('\n');
            }
            void Sample(string name, string labels, double value) =>
                sb.Append(name).Append('{').Append(labels).Append("} ").Append(value.ToString(CultureInfo.InvariantCulture)).Append('\n');

            Family("switchboard_messages_total", "counter", "Messages received, by channel and final status.");
            foreach (var c in channels)
            {
                // Prometheus counters must only go up, so they take the lifetime totals, never the counts since a reset
                var s = stats.GetValueOrDefault(c.Id)?.Lifetime;
                var l = $"channel=\"{Escape(c.Id)}\"";
                Sample("switchboard_messages_total", l + ",status=\"received\"", s?.Received ?? 0);
                Sample("switchboard_messages_total", l + ",status=\"sent\"", s?.Sent ?? 0);
                Sample("switchboard_messages_total", l + ",status=\"filtered\"", s?.Filtered ?? 0);
                Sample("switchboard_messages_total", l + ",status=\"error\"", s?.Errored ?? 0);
            }
            Family("switchboard_queue_depth", "gauge", "Messages waiting in a destination queue.");
            foreach (var c in channels)
                foreach (var d in c.Destinations)
                    Sample("switchboard_queue_depth", $"channel=\"{Escape(c.Id)}\",destination=\"{Escape(d.Name)}\"", d.QueueDepth);
            Family("switchboard_channel_up", "gauge", "1 when the channel is started, 0.5 paused, 0 otherwise.");
            foreach (var c in channels)
                Sample("switchboard_channel_up", $"channel=\"{Escape(c.Id)}\"", c.State switch { ChannelState.Started => 1, ChannelState.Paused => 0.5, _ => 0 });
            Family("switchboard_last_message_age_seconds", "gauge", "Seconds since the channel last received a message; alert on silence.");
            foreach (var c in channels)
                if (stats.GetValueOrDefault(c.Id)?.LastMessageAt is { } last)
                    Sample("switchboard_last_message_age_seconds", $"channel=\"{Escape(c.Id)}\"", Math.Round((DateTimeOffset.UtcNow - last).TotalSeconds));
            return Results.Text(sb.ToString(), "text/plain; version=0.0.4");
        }).AllowAnonymous();

    private static string Escape(string s) => s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}

/// <summary>Ready when the store answers and no enabled channel failed to start.</summary>
public sealed class EngineHealthCheck(ChannelEngine engine) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            await engine.Store.StatisticsAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("Message store unavailable: " + ex.Message);
        }
        var failed = engine.Channels.Where(c => c.Definition.Enabled && c.State == ChannelState.Failed).Select(c => c.Definition.Id).ToList();
        return failed.Count == 0
            ? HealthCheckResult.Healthy($"{engine.Channels.Count} channels")
            : HealthCheckResult.Degraded("Failed channels: " + string.Join(", ", failed));
    }
}
