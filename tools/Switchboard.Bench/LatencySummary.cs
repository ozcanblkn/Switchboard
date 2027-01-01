namespace Switchboard.Bench;

/// <summary>Latency percentiles in milliseconds, computed from every sample (no buckets, no sampling).</summary>
public sealed record LatencySummary(double Mean, double P50, double P95, double P99, double Max)
{
    /// <summary>Sorts <paramref name="ticks"/> in place (Stopwatch ticks) and reads the percentiles by nearest rank:
    /// p99 is the smallest sample that is at least as large as 99 % of all samples.</summary>
    public static LatencySummary FromTicks(long[] ticks, long frequency)
    {
        if (ticks.Length == 0) return new LatencySummary(0, 0, 0, 0, 0);
        Array.Sort(ticks);
        var toMs = 1000.0 / frequency;
        double At(double p) => ticks[Math.Clamp((int)Math.Ceiling(p * ticks.Length) - 1, 0, ticks.Length - 1)] * toMs;
        double sum = 0;
        foreach (var t in ticks) sum += t;
        return new LatencySummary(sum / ticks.Length * toMs, At(0.50), At(0.95), At(0.99), ticks[^1] * toMs);
    }
}
