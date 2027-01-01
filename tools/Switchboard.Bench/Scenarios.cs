using Switchboard.Channels;

namespace Switchboard.Bench;

/// <summary>
/// The channels the benchmark deploys. Each builds on the previous one, so the difference between two results is the
/// cost of what was added: declarative steps, then a JavaScript step, then a queue in front of the destination.
/// </summary>
public static class Scenarios
{
    public const string Passthrough = "passthrough";
    public const string Transform = "transform";
    public const string TransformScript = "transform+script";
    public const string Queued = "queued";

    public static readonly IReadOnlyList<string> All = [Passthrough, Transform, TransformScript, Queued];

    /// <summary>A channel listening on <paramref name="sourcePort"/> and delivering to an MLLP receiver on
    /// <paramref name="destinationPort"/>. Every synthetic message passes the filter, so all of them are delivered.</summary>
    public static ChannelDefinition Build(string scenario, int sourcePort, int destinationPort)
    {
        var passthrough = scenario == Passthrough;
        var script = scenario is TransformScript or Queued;
        return new ChannelDefinition
        {
            Id = "bench",
            Name = $"Benchmark ({scenario})",
            Source = new MllpSource { Host = "127.0.0.1", Port = sourcePort, Response = ResponseMode.AfterProcessing },
            Filter = passthrough ? null : new FilterDefinition
            {
                Rules =
                [
                    new FilterRule { Name = "ADT only", Field = "MSH-9.1", Op = FilterOperator.Equals, Value = "ADT" },
                    new FilterRule { Name = "Known events", Field = "MSH-9.2", Op = FilterOperator.In, Values = ["A01", "A02", "A03", "A08"] },
                ],
            },
            Transformer = passthrough ? [] : [.. DeclarativeSteps(), .. script ? ScriptSteps() : []],
            Metadata = passthrough ? [] : [new MetadataColumn { Name = "mrn", Field = "PID-3.1" }],
            Destinations =
            [
                new MllpDestination
                {
                    Name = "emr",
                    Host = "127.0.0.1",
                    Port = destinationPort,
                    Queue = new QueueSettings { Mode = scenario == Queued ? QueueMode.Always : QueueMode.OnFailure, RetryIntervalSeconds = 1 },
                },
            ],
        };
    }

    private static IEnumerable<TransformStep> DeclarativeSteps() =>
    [
        new MapStep
        {
            Name = "Ward display name",
            Field = "PV1-3.1",
            Target = "PV1-3.9",
            Table = new Dictionary<string, string> { ["ICU"] = "Intensive care", ["CCU"] = "Coronary care", ["MED"] = "Medical", ["SUR"] = "Surgical", ["PED"] = "Paediatrics" },
        },
        new SetStep { Name = "Receiving application", Field = "MSH-5", Value = "EMR" },
        new CopyStep { Name = "Visit number", From = "PV1-19.1", To = "PID-18.1" },
        new ToMapStep { Key = "mrn", Field = "PID-3.1" },
    ];

    private static IEnumerable<TransformStep> ScriptSteps() =>
    [
        new ScriptStep
        {
            Name = "Normalise name",
            Code = """
                var family = msg.get('PID-5.1');
                msg.set('PID-5.1', family.toUpperCase());
                channelMap.put('patient', family + ', ' + msg.get('PID-5.2'));
                """,
        },
    ];
}
