using System.Globalization;
using System.Text.Json;
using Switchboard.Bench;

BenchOptions options;
try
{
    options = BenchOptions.Parse(args);
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine();
    Console.Error.WriteLine(BenchOptions.Usage);
    return 2;
}

if (options.Help)
{
    Console.WriteLine(BenchOptions.Usage);
    return 0;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var environment = BenchEnvironment.Current();
if (!options.Json)
{
    Console.WriteLine($"{environment.Os}, {environment.Runtime}, {environment.Architecture}, {environment.ProcessorCount} logical CPUs, " +
        $"{environment.Configuration} build, {(environment.ServerGc ? "server" : "workstation")} GC");
    if (environment.Configuration != "Release") Console.WriteLine("Debug build: these numbers are not representative. Run with -c Release.");
    Console.WriteLine($"{options.Messages} messages after {options.Warmup} warm-up messages, {options.Connections} connections");
    Console.WriteLine();
    Console.WriteLine($"{"Scenario",-18} {"msg/s",9} {"p50 ms",8} {"p95 ms",8} {"p99 ms",8} {"max ms",8} {"errors",7} {"drain s",8}");
}

var results = new List<BenchResult>();
try
{
    foreach (var scenario in options.Scenarios)
    {
        var r = await BenchmarkHarness.RunAsync(scenario, options, cts.Token);
        results.Add(r);
        if (options.Json) continue;
        var l = r.AckLatencyMs;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{r.Scenario,-18} {r.MessagesPerSecond,9:F0} {l.P50,8:F2} {l.P95,8:F2} {l.P99,8:F2} {l.Max,8:F2} {r.Errors,7} {(r.DrainSeconds is { } d ? d.ToString("F2", CultureInfo.InvariantCulture) : "-"),8}"));
    }
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Cancelled.");
    return 130;
}

if (options.Json)
{
    var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
    Console.WriteLine(JsonSerializer.Serialize(new BenchReport(environment, results), json));
}
return results.Any(r => r.Errors > 0 || r.Delivered != r.Messages) ? 1 : 0;
