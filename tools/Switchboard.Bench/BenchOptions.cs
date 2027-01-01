using System.Globalization;

namespace Switchboard.Bench;

public sealed record BenchOptions
{
    public int Messages { get; init; } = 20_000;
    public int Connections { get; init; } = 4;
    public int Warmup { get; init; } = 2_000;
    public IReadOnlyList<string> Scenarios { get; init; } = [Bench.Scenarios.TransformScript];
    public bool Json { get; init; }
    public bool Help { get; init; }

    public const string Usage = """
        Usage: Switchboard.Bench [options]

          --messages <n>       messages to measure (default 20000)
          --connections <n>    concurrent MLLP clients, 1 to 100 (default 4)
          --warmup <n>         messages sent first and not measured (default 2000)
          --scenario <name>    passthrough, transform, transform+script, queued or all (default transform+script)
          --json               print the results as JSON instead of a table
          --help               show this help
        """;

    /// <exception cref="ArgumentException">An option is unknown, missing its value or out of range.</exception>
    public static BenchOptions Parse(IReadOnlyList<string> args)
    {
        var options = new BenchOptions();
        for (var i = 0; i < args.Count; i++)
        {
            string Value() => i + 1 < args.Count ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            options = args[i] switch
            {
                "--messages" => options with { Messages = Number("--messages", Value(), min: 1) },
                "--connections" => options with { Connections = Number("--connections", Value(), min: 1, max: 100) },
                "--warmup" => options with { Warmup = Number("--warmup", Value(), min: 0) },
                "--scenario" => options with { Scenarios = ScenarioList(Value()) },
                "--json" => options with { Json = true },
                "--help" or "-h" => options with { Help = true },
                var other => throw new ArgumentException($"Unknown option '{other}'."),
            };
        }
        return options;
    }

    private static int Number(string name, string text, int min, int max = int.MaxValue) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max
            ? n
            : throw new ArgumentException(max == int.MaxValue
                ? $"{name} must be a whole number of at least {min}."
                : $"{name} must be a whole number from {min} to {max}.");

    private static IReadOnlyList<string> ScenarioList(string name) => name switch
    {
        "all" => Bench.Scenarios.All,
        _ when Bench.Scenarios.All.Contains(name) => [name],
        _ => throw new ArgumentException($"Unknown scenario '{name}'. Choose one of {string.Join(", ", Bench.Scenarios.All)} or all."),
    };
}
