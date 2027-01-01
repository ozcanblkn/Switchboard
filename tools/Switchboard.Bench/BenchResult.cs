using System.Runtime;
using System.Runtime.InteropServices;

namespace Switchboard.Bench;

/// <summary>One scenario's outcome. Throughput counts measured messages only, from the first send to the last ACK.</summary>
public sealed record BenchResult(
    string Scenario,
    int Messages,
    int Connections,
    int Warmup,
    double ElapsedSeconds,
    double MessagesPerSecond,
    LatencySummary AckLatencyMs,
    int Errors,
    long Delivered,
    double? DrainSeconds);

/// <summary>Where the numbers came from. The CPU model is not available portably from .NET, so the docs record it
/// separately.</summary>
public sealed record BenchEnvironment(int ProcessorCount, string Os, string Runtime, string Architecture, string Configuration, bool ServerGc)
{
    public static BenchEnvironment Current() => new(
        Environment.ProcessorCount,
        RuntimeInformation.OSDescription,
        RuntimeInformation.FrameworkDescription,
        RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
#if DEBUG
        "Debug",
#else
        "Release",
#endif
        GCSettings.IsServerGC);
}

public sealed record BenchReport(BenchEnvironment Environment, IReadOnlyList<BenchResult> Results);
