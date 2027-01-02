using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Switchboard.Channels;
using Switchboard.Connectors;
using Switchboard.Pipeline;

namespace Switchboard.Tests;

public sealed class DocumentWriterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "switchboard-docs-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static OutboundMessage Message(string content, DataType type = DataType.Hl7v2, long id = 42)
    {
        var channel = Samples.Channel("reports") with { DataType = type };
        return new OutboundMessage(content, new MessageContext(channel, id, MessageContent.Parse(content, type, null), new MessageMaps(new(), new())));
    }

    /// <summary>The decompressed content streams of a PDF, one per page, in file order.</summary>
    private static List<string> ContentStreams(byte[] pdf)
    {
        var text = Encoding.Latin1.GetString(pdf);
        var streams = new List<string>();
        foreach (Match m in Regex.Matches(text, @"<< /Length (\d+) /Filter /FlateDecode >>\nstream\n"))
        {
            var start = m.Index + m.Length;
            var length = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal("\nendstream", text.Substring(start + length, 10));
            using var z = new ZLibStream(new MemoryStream(pdf, start, length), CompressionMode.Decompress);
            using var plain = new MemoryStream();
            z.CopyTo(plain);
            streams.Add(Encoding.Latin1.GetString(plain.ToArray()));
        }
        return streams;
    }

    [Fact]
    public void Pdf_has_a_valid_header_cross_reference_table_and_trailer()
    {
        var pdf = PdfTextWriter.Write("Lab report", "MSH|^~\\&|LAB\rPID|1||MRN1", created: new DateTimeOffset(2027, 1, 2, 9, 30, 0, TimeSpan.FromHours(3)));
        var text = Encoding.Latin1.GetString(pdf);

        Assert.StartsWith("%PDF-1.4\n", text, StringComparison.Ordinal);
        Assert.EndsWith("%%EOF\n", text, StringComparison.Ordinal);
        var startxref = long.Parse(Regex.Match(text, @"startxref\n(\d+)\n%%EOF\n$").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.StartsWith("xref\n0 ", text[(int)startxref..], StringComparison.Ordinal);

        // every cross-reference entry points at the start of its object
        var entries = Regex.Matches(text[(int)startxref..], @"(\d{10}) 00000 n \n");
        Assert.NotEmpty(entries);
        for (var i = 0; i < entries.Count; i++)
        {
            var offset = int.Parse(entries[i].Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            Assert.StartsWith($"{i + 1} 0 obj\n", text[offset..], StringComparison.Ordinal);
        }
        Assert.Contains("/BaseFont /Courier /Encoding /WinAnsiEncoding", text, StringComparison.Ordinal);
        Assert.Contains("/MediaBox [0 0 595.28 841.89]", text, StringComparison.Ordinal);
        Assert.Contains("/CreationDate <FEFF" + Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes("D:20270102093000+03'00'")) + ">", text, StringComparison.Ordinal);
        Assert.Contains("/Title <FEFF" + Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes("Lab report")) + ">", text, StringComparison.Ordinal);

        var page = Assert.Single(ContentStreams(pdf));
        Assert.Contains("/F2 14 Tf", page, StringComparison.Ordinal);
        Assert.Contains("(Lab report) Tj", page, StringComparison.Ordinal);
        // HL7 segments end in CR: each gets its own line, and the backslash in the encoding characters is escaped
        Assert.Contains("(MSH|^~\\\\&|LAB) Tj\nT* (PID|1||MRN1) Tj", page, StringComparison.Ordinal);
        Assert.Contains("(1 / 1) Tj", page, StringComparison.Ordinal);
    }

    [Fact]
    public void Long_text_runs_over_pages_and_letter_size_uses_helvetica_when_not_monospaced()
    {
        var lines = string.Join("\n", Enumerable.Range(1, 150).Select(i => $"OBX|{i}|NM|GLU^Glucose||5.{i % 10}|mmol/L"));
        var pdf = PdfTextWriter.Write(null, lines, PageSize.Letter, fontSize: 10, monospaced: false);
        var text = Encoding.Latin1.GetString(pdf);

        var pages = ContentStreams(pdf);
        // 792 pt less two 50 pt margins, at 12.5 pt a line, is 55 lines a page
        Assert.Equal(3, pages.Count);
        Assert.Contains("/Count 3", text, StringComparison.Ordinal);
        Assert.Contains("/MediaBox [0 0 612 792]", text, StringComparison.Ordinal);
        Assert.Contains("/BaseFont /Helvetica /Encoding", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/Title", text, StringComparison.Ordinal);
        Assert.Contains("(OBX|55|NM|GLU^Glucose||5.5|mmol/L) Tj\nET", pages[0], StringComparison.Ordinal);
        Assert.Contains("(OBX|56|", pages[1], StringComparison.Ordinal);
        Assert.Contains("(3 / 3) Tj", pages[2], StringComparison.Ordinal);
        Assert.Equal(150, pages.Sum(p => Regex.Matches(p, @"\(OBX\|").Count));
    }

    [Fact]
    public void Wrapping_breaks_at_spaces_then_mid_word_and_keeps_blank_lines()
    {
        // Courier is 0.6 of the font size wide: 60 pt at size 10 fits ten characters
        Assert.Equal(["alpha beta", "gamma"], PdfTextWriter.Wrap("alpha beta gamma", 60, 10, monospaced: true, bold: false));
        Assert.Equal(["abcdefghij", "klmno"], PdfTextWriter.Wrap("abcdefghijklmno", 60, 10, true, false));
        Assert.Equal(["one", "", "two"], PdfTextWriter.Wrap("one\r\n\r\ntwo\n\n\n", 600, 10, true, false));
        Assert.Equal(["    x"], PdfTextWriter.Wrap("\tx", 600, 10, true, false));
        Assert.Empty(PdfTextWriter.Wrap("", 600, 10, true, false));
        Assert.Equal([0], PdfTextWriter.Paginate(10, 20, 0));
        Assert.Equal([10, 20, 5], PdfTextWriter.Paginate(10, 20, 35));
    }

    [Fact]
    public void Characters_outside_win_ansi_fall_back_to_their_base_letter()
    {
        Assert.Equal((byte)'é', PdfTextWriter.ToWinAnsi('é'));
        Assert.Equal((byte)0x80, PdfTextWriter.ToWinAnsi('€'));
        Assert.Equal((byte)0x93, PdfTextWriter.ToWinAnsi('“'));
        Assert.Equal((byte)'s', PdfTextWriter.ToWinAnsi('ş'));
        Assert.Equal((byte)'g', PdfTextWriter.ToWinAnsi('ğ'));
        Assert.Equal((byte)'i', PdfTextWriter.ToWinAnsi('ı'));
        Assert.Equal((byte)'I', PdfTextWriter.ToWinAnsi('İ'));
        Assert.Equal((byte)'?', PdfTextWriter.ToWinAnsi('中'));

        var page = ContentStreams(PdfTextWriter.Write(null, "Şule Öztürk (ward 4)"))[0];
        Assert.Contains("(Sule \\326zt\\374rk \\(ward 4\\)) Tj", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_destination_writes_a_pdf_named_from_the_message()
    {
        var destination = new DocumentDestination { Name = "report", Directory = _dir, FileName = "${messageId}-${PID-3.1}.pdf", Title = "Admission ${PID-5}" };
        await using var connector = new DocumentDestinationConnector(destination);

        var result = await connector.SendAsync(Message(Samples.Adt(mrn: "MRN7")), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        var path = Path.Combine(_dir, "42-MRN7.pdf");
        Assert.Equal(path, result.Response);
        Assert.Empty(Directory.GetFiles(_dir, "*.part"));
        var pdf = await File.ReadAllBytesAsync(path);
        Assert.Contains("(Admission Doe^Jane) Tj", ContentStreams(pdf)[0], StringComparison.Ordinal);
        Assert.Equal("PDF " + _dir + "/${messageId}-${PID-3.1}.pdf", connector.Endpoint);
    }

    [Fact]
    public async Task File_names_cannot_leave_the_directory()
    {
        await using var connector = new DocumentDestinationConnector(new DocumentDestination { Name = "report", Directory = _dir, FileName = "../${PID-3.1}.txt", Format = DocumentFormat.Text });

        var escaped = await connector.SendAsync(Message(Samples.Adt(mrn: "MRN7")), CancellationToken.None);
        Assert.False(escaped.Success);
        Assert.False(escaped.Retryable);

        // a value with a slash in it is a name, not a path
        await using var fromValue = new DocumentDestinationConnector(new DocumentDestination { Name = "report", Directory = _dir, FileName = "${PID-3.1}.txt", Format = DocumentFormat.Text });
        var ok = await fromValue.SendAsync(Message(Samples.Adt(mrn: "../../etc")), CancellationToken.None);
        Assert.True(ok.Success, ok.Error);
        Assert.Equal(Path.Combine(_dir, ".._.._etc.txt"), ok.Response);
    }

    [Fact]
    public void Html_output_escapes_the_message_and_template_values()
    {
        var hostile = """{"name":"<script>alert(1)</script>","ward":"4 & 5"}""";
        var plain = Encoding.UTF8.GetString(DocumentDestinationConnector.Render(
            new DocumentDestination { Name = "d", Directory = _dir, Format = DocumentFormat.Html, Title = "Ward ${ward}" }, Message(hostile, DataType.Json)));
        Assert.StartsWith("<!DOCTYPE html>", plain, StringComparison.Ordinal);
        Assert.Contains("<title>Ward 4 &amp; 5</title>", plain, StringComparison.Ordinal);
        Assert.Contains("<pre>{&quot;name&quot;:&quot;&lt;script&gt;", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", plain, StringComparison.Ordinal);

        var template = Encoding.UTF8.GetString(DocumentDestinationConnector.Render(new DocumentDestination
        {
            Name = "d", Directory = _dir, Format = DocumentFormat.Html, HtmlTemplate = true,
            Template = "<html><body><h2>${name}</h2><p>Ward ${ward}</p></body></html>",
        }, Message(hostile, DataType.Json)));
        Assert.Equal("<html><body><h2>&lt;script&gt;alert(1)&lt;/script&gt;</h2><p>Ward 4 &amp; 5</p></body></html>", template);
    }

    [Fact]
    public void Text_output_and_pdf_from_an_html_template()
    {
        var json = """{"patient":"Doe^Jane","results":[{"code":"GLU","value":"5.4"}]}""";
        var text = Encoding.UTF8.GetString(DocumentDestinationConnector.Render(new DocumentDestination
        {
            Name = "d", Directory = _dir, Format = DocumentFormat.Text, Title = "Results", Template = "Patient: ${patient}\nGlucose: ${results[0].value}",
        }, Message(json, DataType.Json)));
        Assert.Equal("Results\n\nPatient: Doe^Jane\nGlucose: 5.4", text);

        var pdf = DocumentDestinationConnector.Render(new DocumentDestination
        {
            Name = "d", Directory = _dir, HtmlTemplate = true,
            Template = "<h1>Results</h1><table><tr><td>Patient</td><td>${patient}</td></tr></table><p>Raw:</p><pre>${message}</pre>",
        }, Message(json, DataType.Json));
        var page = ContentStreams(pdf)[0];
        Assert.Contains("(Results) Tj\nT* () Tj\nT* (Patient    Doe^Jane) Tj", page, StringComparison.Ordinal);
        Assert.Contains("(" + json + ") Tj", page, StringComparison.Ordinal);
    }

    [Fact]
    public void Html_becomes_readable_text()
    {
        const string html = """
            <html><head><title>x</title><style>p{color:red}</style></head>
            <body>
              <h1>Discharge   summary</h1>
              <!-- internal note -->
              <p>Patient:&nbsp;Doe&amp;Jane<br>Ward 4</p>
              <ul><li>Rest</li><li>Fluids</li></ul>
              <table><tr><th>Test</th><th>Value</th></tr><tr><td>GLU</td><td>5.4</td></tr></table>
              <pre>  keep   this
              spacing</pre>
              <script>document.write('no')</script>
            </body></html>
            """;

        var text = HtmlText.ToText(html);

        Assert.Equal("Discharge summary\n\nPatient:\u00A0Doe&Jane\nWard 4\n\n- Rest\n- Fluids\n\nTest\tValue\nGLU\t5.4\n\n  keep   this\n  spacing", text.Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    [Fact]
    public void Validation_requires_a_directory_and_sensible_settings()
    {
        IReadOnlyList<string> Errors(DocumentDestination d) => ChannelValidator.Validate(Samples.Channel("t", null, d), []);

        Assert.Empty(Errors(new DocumentDestination { Name = "d", Directory = "/srv/reports" }));
        Assert.Contains("destinations[0].directory is required.", Errors(new DocumentDestination { Name = "d", Directory = " " }));
        Assert.Contains("destinations[0].fileName is required.", Errors(new DocumentDestination { Name = "d", Directory = "out", FileName = "" }));
        Assert.Contains(Errors(new DocumentDestination { Name = "d", Directory = "out", FontSize = 100 }), e => e.StartsWith("destinations[0].fontSize", StringComparison.Ordinal));
        Assert.Contains(Errors(new DocumentDestination { Name = "d", Directory = "out", HtmlTemplate = true }), e => e.StartsWith("destinations[0].htmlTemplate", StringComparison.Ordinal));

        var json = ChannelJson.Serialize(Samples.Channel("t", null, new DocumentDestination { Name = "d", Directory = "out", Format = DocumentFormat.Html, PageSize = PageSize.Letter }));
        Assert.Contains("\"type\": \"document\"", json, StringComparison.Ordinal);
        var back = Assert.IsType<DocumentDestination>(ChannelJson.Deserialize(json).Destinations.Single());
        Assert.Equal((DocumentFormat.Html, PageSize.Letter), (back.Format, back.PageSize));
    }
}
