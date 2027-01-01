using System.Text;
using BenchmarkDotNet.Attributes;
using Switchboard.Hl7;

namespace Switchboard.Bench.Micro;

/// <summary>The HL7 operations every message goes through: parse, read and write fields by path, encode.</summary>
[MemoryDiagnoser]
public class Hl7Benchmarks
{
    private readonly string _adt = SyntheticAdt.Create(42);
    private readonly string _oru = Oru(observations: 20);
    private Hl7Message _message = null!;

    [GlobalSetup]
    public void Setup() => _message = Hl7Message.Parse(_adt);

    [Benchmark(Description = "Parse ADT (7 segments)")]
    public Hl7Message ParseAdt() => Hl7Message.Parse(_adt);

    [Benchmark(Description = "Parse ORU (23 segments)")]
    public Hl7Message ParseOru() => Hl7Message.Parse(_oru);

    [Benchmark(Description = "Encode unchanged")]
    public string Encode() => _message.ToString();

    [Benchmark(Description = "Get PID-5.1")]
    public string GetComponent() => _message.Get("PID-5.1");

    [Benchmark(Description = "Get PID-3[2].1")]
    public string GetRepetition() => _message.Get("PID-3[2].1");

    [Benchmark(Description = "Set PV1-3.9")]
    public void SetComponent() => _message.Set("PV1-3.9", "Intensive care");

    [Benchmark(Description = "Parse, set 3 fields, encode")]
    public string RoundTrip()
    {
        var m = Hl7Message.Parse(_adt);
        m.Set("MSH-5", "EMR");
        m.Set("PV1-3.9", "Intensive care");
        m.Set("PID-5.1", m.Get("PID-5.1").ToUpperInvariant());
        return m.ToString();
    }

    [Benchmark(Description = "Build ACK")]
    public string Ack() => Acknowledgement.Create(_message, AckCode.Accept).ToString();

    private static string Oru(int observations)
    {
        var sb = new StringBuilder("MSH|^~\\&|LAB|NORTH|EMR|NORTH|20270101120000||ORU^R01|9|P|2.5\r")
            .Append("PID|1||100042^^^NORTH^MR||Doe^Jane||19800101|F\r")
            .Append("OBR|1|ORD1||CMP^Metabolic panel\r");
        for (var i = 1; i <= observations; i++) sb.Append($"OBX|{i}|NM|{1000 + i}-1^Analyte {i}^LN||{i * 1.5:F1}|mmol/L|1-10|N|||F\r");
        return sb.ToString();
    }
}
