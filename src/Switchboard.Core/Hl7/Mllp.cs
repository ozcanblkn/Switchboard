using System.Buffers;
using System.Text;

namespace Switchboard.Hl7;

/// <summary>Minimal Lower Layer Protocol (HL7 v2 Implementation Guide, appendix C): &lt;VT&gt; payload &lt;FS&gt;&lt;CR&gt;.</summary>
public static class Mllp
{
    public const byte StartBlock = 0x0B;
    public const byte EndBlock = 0x1C;
    public const byte CarriageReturn = 0x0D;

    public static byte[] Frame(string message, Encoding encoding)
    {
        var payload = encoding.GetBytes(message);
        var framed = new byte[payload.Length + 3];
        framed[0] = StartBlock;
        payload.CopyTo(framed, 1);
        framed[^2] = EndBlock;
        framed[^1] = CarriageReturn;
        return framed;
    }

    /// <summary>Reads one framed message. Bytes before the start block are discarded (line noise, keep-alives).
    /// Returns null at end of stream.</summary>
    /// <exception cref="InvalidDataException">The frame exceeds <paramref name="maxBytes"/>.</exception>
    public static async Task<string?> ReadAsync(Stream stream, Encoding encoding, int maxBytes, CancellationToken ct)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        var one = new byte[1];
        var inFrame = false;
        var sawEnd = false;
        while (true)
        {
            var n = await stream.ReadAsync(one, ct).ConfigureAwait(false);
            if (n == 0) return null;
            var b = one[0];
            if (!inFrame)
            {
                if (b == StartBlock) inFrame = true;
                continue;
            }
            if (sawEnd)
            {
                if (b == CarriageReturn) return encoding.GetString(buffer.WrittenSpan);
                buffer.Write([EndBlock]); // a lone FS inside the payload: keep it and carry on
                sawEnd = false;
            }
            if (b == EndBlock)
            {
                sawEnd = true;
                continue;
            }
            if (b == StartBlock)
            {
                buffer.Clear(); // a new frame started before the old one ended: the old one is lost
                continue;
            }
            if (buffer.WrittenCount >= maxBytes) throw new InvalidDataException($"MLLP frame exceeds {maxBytes} bytes.");
            buffer.Write([b]);
        }
    }
}
