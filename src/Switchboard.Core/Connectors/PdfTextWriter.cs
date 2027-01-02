using System.Globalization;
using System.IO.Compression;
using System.Text;
using Switchboard.Channels;

namespace Switchboard.Connectors;

/// <summary>
/// Writes text as a PDF 1.4 document with the standard Courier or Helvetica fonts, which every PDF reader has, so no
/// font is embedded. Lines wrap at the page width and pages break as needed, with a page number at the foot.
/// Text is encoded as WinAnsi (Windows-1252): letters outside it lose their accents (ş becomes s), and anything else
/// becomes '?'.
/// </summary>
public static class PdfTextWriter
{
    private const double Margin = 50;

    // Helvetica advance widths (per 1000 units of the font size) for ASCII 32 to 126, from the font's metrics
    private static readonly short[] HelveticaWidths =
    [
        278, 278, 355, 556, 556, 889, 667, 191, 333, 333, 389, 584, 278, 333, 278, 278,
        556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 278, 278, 584, 584, 584, 556,
        1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833, 722, 778,
        667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556,
        333, 556, 556, 500, 556, 556, 278, 556, 556, 222, 222, 500, 222, 833, 556, 556,
        556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584,
    ];

    // the WinAnsi code points 0x80 to 0x9F that differ from Latin-1
    private static readonly Dictionary<char, byte> WinAnsiExtras = new()
    {
        ['€'] = 0x80, ['‚'] = 0x82, ['ƒ'] = 0x83, ['„'] = 0x84, ['…'] = 0x85, ['†'] = 0x86, ['‡'] = 0x87, ['ˆ'] = 0x88,
        ['‰'] = 0x89, ['Š'] = 0x8A, ['‹'] = 0x8B, ['Œ'] = 0x8C, ['Ž'] = 0x8E, ['‘'] = 0x91, ['’'] = 0x92, ['“'] = 0x93,
        ['”'] = 0x94, ['•'] = 0x95, ['–'] = 0x96, ['—'] = 0x97, ['˜'] = 0x98, ['™'] = 0x99, ['š'] = 0x9A, ['›'] = 0x9B,
        ['œ'] = 0x9C, ['ž'] = 0x9E, ['Ÿ'] = 0x9F,
    };

    public static byte[] Write(string? title, string text, PageSize pageSize = PageSize.A4, int fontSize = 10, bool monospaced = true, DateTimeOffset? created = null)
    {
        var (width, height) = pageSize == PageSize.Letter ? (612.0, 792.0) : (595.28, 841.89);
        var size = Math.Clamp(fontSize, 4, 72);
        var leading = size * 1.25;
        var titleSize = size + 4;
        var usable = width - 2 * Margin;

        var titleLines = string.IsNullOrWhiteSpace(title) ? [] : Wrap(title.Trim(), usable, titleSize, monospaced, bold: true);
        var bodyLines = Wrap(text, usable, size, monospaced, bold: false);
        var titleHeight = titleLines.Count > 0 ? titleLines.Count * titleSize * 1.25 + leading : 0;
        var pages = Paginate((int)Math.Floor((height - 2 * Margin - titleHeight) / leading), (int)Math.Floor((height - 2 * Margin) / leading), bodyLines.Count);

        var body = monospaced ? "Courier" : "Helvetica";
        var pdf = new PdfBuilder();
        var catalog = pdf.Reserve();
        var pagesId = pdf.Reserve();
        var regular = pdf.Add($"<< /Type /Font /Subtype /Type1 /BaseFont /{body} /Encoding /WinAnsiEncoding >>");
        var bold = pdf.Add($"<< /Type /Font /Subtype /Type1 /BaseFont /{body}-Bold /Encoding /WinAnsiEncoding >>");
        var footer = pdf.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        var info = pdf.Add($"<< /Producer {TextString("Switchboard")} /CreationDate {TextString(PdfDate(created ?? DateTimeOffset.Now))}"
            + (titleLines.Count > 0 ? $" /Title {TextString(title!.Trim())}" : "") + " >>");

        var kids = new List<int>();
        var line = 0;
        for (var p = 0; p < pages.Count; p++)
        {
            var sb = new StringBuilder();
            var y = height - Margin;
            if (p == 0 && titleLines.Count > 0)
            {
                foreach (var t in titleLines)
                {
                    y -= titleSize;
                    sb.Append(Inv($"BT /F2 {titleSize} Tf {Margin:0.##} {y:0.##} Td ")).Append(Literal(t)).Append(" Tj ET\n");
                    y -= titleSize * 0.25;
                }
                y -= leading;
            }
            var count = pages[p];
            if (count > 0)
            {
                sb.Append(Inv($"BT /F1 {size} Tf {leading:0.##} TL {Margin:0.##} {y - size:0.##} Td\n"));
                for (var i = 0; i < count; i++, line++)
                {
                    if (i > 0) sb.Append("T* ");
                    sb.Append(Literal(bodyLines[line])).Append(" Tj\n");
                }
                sb.Append("ET\n");
            }
            var number = $"{p + 1} / {pages.Count}";
            sb.Append(Inv($"BT /F3 8 Tf {(width - Measure(number, 8, false, false)) / 2:0.##} {Margin / 2:0.##} Td ")).Append(Literal(number)).Append(" Tj ET\n");

            var content = pdf.AddStream(Encoding.Latin1.GetBytes(sb.ToString()));
            kids.Add(pdf.Add(Inv($"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 {width:0.##} {height:0.##}] ")
                + $"/Resources << /Font << /F1 {regular} 0 R /F2 {bold} 0 R /F3 {footer} 0 R >> >> /Contents {content} 0 R >>"));
        }
        pdf.Set(pagesId, $"<< /Type /Pages /Kids [{string.Join(' ', kids.Select(k => $"{k} 0 R"))}] /Count {kids.Count} >>");
        pdf.Set(catalog, $"<< /Type /Catalog /Pages {pagesId} 0 R >>");
        return pdf.Build(catalog, info);
    }

    /// <summary>Lines per page: the first page gives up the room the title takes. There is always at least one page.</summary>
    public static List<int> Paginate(int firstPage, int perPage, int lines)
    {
        perPage = Math.Max(1, perPage);
        var pages = new List<int> { Math.Min(lines, Math.Max(1, firstPage)) };
        for (var left = lines - pages[0]; left > 0; left -= perPage) pages.Add(Math.Min(left, perPage));
        return pages;
    }

    /// <summary>Splits text into lines that fit <paramref name="width"/>: at line breaks (CR, LF or CRLF, so HL7 segments
    /// each get a line), then at the last space that fits, or mid-word when a word is longer than the line.</summary>
    public static List<string> Wrap(string text, double width, double size, bool monospaced, bool bold)
    {
        var lines = new List<string>();
        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            var rest = raw.Replace("\t", "    ", StringComparison.Ordinal).TrimEnd();
            if (rest.Length == 0)
            {
                lines.Add("");
                continue;
            }
            while (rest.Length > 0)
            {
                var fit = 0;
                double used = 0;
                while (fit < rest.Length && (used += Width(rest[fit], size, monospaced, bold)) <= width) fit++;
                if (fit == rest.Length)
                {
                    lines.Add(rest);
                    break;
                }
                var space = rest.LastIndexOf(' ', fit); // a space right after the last character that fits is a clean break too
                var cut = space > 0 ? space : Math.Max(1, fit);
                lines.Add(rest[..cut].TrimEnd());
                rest = rest[cut..].TrimStart();
            }
        }
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    private static double Measure(string text, double size, bool monospaced, bool bold) => text.Sum(c => Width(c, size, monospaced, bold));

    private static double Width(char c, double size, bool monospaced, bool bold)
    {
        if (monospaced) return size * 0.6;
        var b = Fold(c);
        // bold Helvetica runs about 5% wider; erring wide only wraps a little early
        var units = b is >= ' ' and <= '~' ? HelveticaWidths[b - ' '] : 667;
        return size * units / 1000.0 * (bold ? 1.06 : 1.0);
    }

    /// <summary>The WinAnsi byte for a character: itself in Latin-1, the 0x80-0x9F extras, the base letter of an
    /// accented one, or '?'.</summary>
    public static byte ToWinAnsi(char c)
    {
        if (c is >= ' ' and <= '~' or >= '\u00A0' and <= '\u00FF') return (byte)c;
        if (WinAnsiExtras.TryGetValue(c, out var extra)) return extra;
        var b = Fold(c);
        return b is >= ' ' and <= '~' ? (byte)b : (byte)'?';
    }

    private static char Fold(char c)
    {
        if (c <= '~') return c;
        var decomposed = c.ToString().Normalize(NormalizationForm.FormD);
        return decomposed.Length > 0 && decomposed[0] <= '~' ? decomposed[0] : c switch
        {
            'ı' => 'i', 'ø' => 'o', 'Ø' => 'O', 'ł' => 'l', 'Ł' => 'L', 'đ' => 'd', 'Đ' => 'D',
            _ => c <= '\u00FF' ? c : '?',
        };
    }

    /// <summary>A PDF literal string in WinAnsi, with the delimiters escaped and bytes above 126 written in octal.</summary>
    private static string Literal(string text)
    {
        var sb = new StringBuilder(text.Length + 2).Append('(');
        foreach (var c in text)
        {
            var b = ToWinAnsi(c);
            if (b is (byte)'(' or (byte)')' or (byte)'\\') sb.Append('\\').Append((char)b);
            else if (b > 126) sb.Append('\\').Append(Convert.ToString(b, 8).PadLeft(3, '0'));
            else sb.Append((char)b);
        }
        return sb.Append(')').ToString();
    }

    /// <summary>A text string outside content streams (document information): UTF-16BE with a byte order mark, so any script survives.</summary>
    private static string TextString(string text) => "<FEFF" + Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(text)) + ">";

    private static string PdfDate(DateTimeOffset at)
    {
        var offset = at.Offset;
        var sign = offset < TimeSpan.Zero ? '-' : '+';
        return string.Create(CultureInfo.InvariantCulture, $"D:{at:yyyyMMddHHmmss}{sign}{Math.Abs(offset.Hours):00}'{Math.Abs(offset.Minutes):00}'");
    }

    private static string Inv(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Numbered objects, a cross-reference table and a trailer.</summary>
    private sealed class PdfBuilder
    {
        private readonly List<byte[]?> _objects = [];

        public int Reserve()
        {
            _objects.Add(null);
            return _objects.Count;
        }

        public int Add(string body)
        {
            _objects.Add(Encoding.Latin1.GetBytes(body));
            return _objects.Count;
        }

        public void Set(int id, string body) => _objects[id - 1] = Encoding.Latin1.GetBytes(body);

        public int AddStream(byte[] data)
        {
            using var packed = new MemoryStream();
            using (var z = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data);
            var head = Encoding.Latin1.GetBytes($"<< /Length {packed.Length} /Filter /FlateDecode >>\nstream\n");
            var tail = "\nendstream"u8;
            _objects.Add([.. head, .. packed.ToArray(), .. tail]);
            return _objects.Count;
        }

        public byte[] Build(int root, int info)
        {
            using var output = new MemoryStream();
            // the second line marks the file as binary for tools that guess from the first bytes
            output.Write(Encoding.Latin1.GetBytes("%PDF-1.4\n%\u00E2\u00E3\u00CF\u00D3\n"));
            var offsets = new long[_objects.Count];
            for (var i = 0; i < _objects.Count; i++)
            {
                offsets[i] = output.Position;
                output.Write(Encoding.Latin1.GetBytes($"{i + 1} 0 obj\n"));
                output.Write(_objects[i] ?? throw new InvalidOperationException($"PDF object {i + 1} was reserved but never written."));
                output.Write("\nendobj\n"u8);
            }
            var xref = output.Position;
            var sb = new StringBuilder();
            sb.Append(CultureInfo.InvariantCulture, $"xref\n0 {_objects.Count + 1}\n0000000000 65535 f \n");
            foreach (var offset in offsets) sb.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
            sb.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {_objects.Count + 1} /Root {root} 0 R /Info {info} 0 R >>\nstartxref\n{xref}\n%%EOF\n");
            output.Write(Encoding.Latin1.GetBytes(sb.ToString()));
            return output.ToArray();
        }
    }
}
