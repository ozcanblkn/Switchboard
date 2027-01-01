using System.Text;
using BenchmarkDotNet.Attributes;
using Switchboard.Hl7;

namespace Switchboard.Bench.Micro;

/// <summary>MLLP framing and unframing in memory, without a socket, so the cost of the codec itself is visible.</summary>
[MemoryDiagnoser]
public class MllpBenchmarks
{
    private readonly string _adt = SyntheticAdt.Create(42);
    private readonly MemoryStream _framed = new();
    private BufferedStream _reader = null!;

    [GlobalSetup]
    public void Setup()
    {
        _framed.Write(Mllp.Frame(_adt, Encoding.UTF8));
        _reader = new BufferedStream(_framed, 8192);
    }

    [Benchmark(Description = "Frame ADT")]
    public byte[] Frame() => Mllp.Frame(_adt, Encoding.UTF8);

    [Benchmark(Description = "Read framed ADT")]
    public async Task<string?> Read()
    {
        _reader.Position = 0; // seeks the memory stream and drops what the buffer held
        return await Mllp.ReadAsync(_reader, Encoding.UTF8, 1 << 20, CancellationToken.None);
    }
}
