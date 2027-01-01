using System.Text;

namespace Switchboard.Connectors;

public static class TextEncodings
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Resolves an encoding name. UTF-8 never writes a byte-order mark: HL7 and JSON receivers choke on it.</summary>
    public static Encoding Get(string name) =>
        name.Replace("-", "", StringComparison.Ordinal).Equals("utf8", StringComparison.OrdinalIgnoreCase) ? Utf8NoBom : Encoding.GetEncoding(name);
}
