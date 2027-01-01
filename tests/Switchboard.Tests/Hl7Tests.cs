using Switchboard.Hl7;

namespace Switchboard.Tests;

public class Hl7Tests
{
    private const string Adt =
        "MSH|^~\\&|HIS|NORTH|EMR|NORTH|20270101120000||ADT^A01^ADT_A01|MSG0001|P|2.5\r" +
        "EVN|A01|20270101120000\r" +
        "PID|1||MRN123^^^NORTH^MR~TR4455^^^NVI^NI||Doe^Jane^Q||19800101|F\r" +
        "PV1|1|I|ICU^01^A\r" +
        "OBX|1|NM|8867-4^Heart rate^LN||72|/min\r" +
        "OBX|2|NM|59408-5^SpO2^LN||97|%\r";

    [Fact]
    public void Reads_fields_components_repetitions_and_occurrences()
    {
        var m = Hl7Message.Parse(Adt);
        Assert.Equal("ADT^A01", m.MessageType);
        Assert.Equal("MSG0001", m.ControlId);
        Assert.Equal("Doe", m.Get("PID-5.1"));
        Assert.Equal("Jane", m.Get("PID-5-2"));               // Terser style
        Assert.Equal("Doe^Jane^Q", m.Get("PID-5"));            // whole field keeps its components
        Assert.Equal("TR4455", m.Get("PID-3[2].1"));           // second repetition
        Assert.Equal("97", m.Get("OBX[2]-5"));                 // second OBX
        Assert.Equal("|", m.Get("MSH-1"));
        Assert.Equal("^~\\&", m.Get("MSH-2"));
        Assert.Equal("", m.Get("PID-30"));
        Assert.Equal("", m.Get("ZZZ-1"));
        Assert.False(m.Exists("NK1"));
        Assert.True(m.Exists("OBX[2]"));
    }

    [Fact]
    public void Round_trips_unchanged_messages_and_normalises_line_endings()
    {
        Assert.Equal(Adt, Hl7Message.Parse(Adt).ToString());
        Assert.Equal(Adt, Hl7Message.Parse(Adt.Replace("\r", "\r\n")).ToString());
        Assert.Equal(Adt, Hl7Message.Parse(Adt.Replace("\r", "\n") + "\n\n").ToString());
    }

    [Fact]
    public void Sets_values_padding_missing_fields_and_components()
    {
        var m = Hl7Message.Parse(Adt);
        m.Set("PV1-3.1", "CCU");
        m.Set("PID-5.4", "Dr");
        m.Set("PID-3[3].1", "X9");
        m.Set("PV1-19", "V100");
        m.Set("ZPI-2.2", "custom");                            // a missing segment is appended
        Assert.Equal("CCU^01^A", m.Get("PV1-3"));
        Assert.Equal("Doe^Jane^Q^Dr", m.Get("PID-5"));
        Assert.Equal("X9", m.Get("PID-3[3].1"));
        Assert.Equal("V100", m.Get("PV1-19"));
        Assert.Equal("ZPI||^custom", m.Segments[^1].ToString());
        Assert.Throws<ArgumentException>(() => m.Set("MSH-2", "x"));
    }

    [Fact]
    public void Escapes_delimiters_in_component_values_and_unescapes_on_read()
    {
        var m = Hl7Message.Parse(Adt);
        m.Set("PID-5.1", "O'Brien|Smith^Jr & Co");
        Assert.Contains("O'Brien\\F\\Smith\\S\\Jr \\T\\ Co", m.ToString());
        Assert.Equal("O'Brien|Smith^Jr & Co", m.Get("PID-5.1"));
        Assert.Equal("line1\nline2", Hl7Escaping.Unescape("line1\\.br\\line2", Hl7Delimiters.Default));
        Assert.Equal("a\r\nb", Hl7Escaping.Unescape("a\\X0D0A\\b", Hl7Delimiters.Default));
        Assert.Equal("keep \\H\\bold\\N\\", Hl7Escaping.Unescape("keep \\H\\bold\\N\\", Hl7Delimiters.Default));
    }

    [Fact]
    public void Honours_non_standard_delimiters()
    {
        var m = Hl7Message.Parse("MSH#*@!%#A#B#C#D#20270101##ADT*A08#1#P#2.3\rPID#1##M1##Roe*Ann\r");
        Assert.Equal("ADT^A08", m.MessageType);
        Assert.Equal("Ann", m.Get("PID-5.2"));
        m.Set("PID-5.1", "R*o");
        Assert.Contains("R!S!o*Ann", m.ToString());
    }

    [Fact]
    public void Adds_and_removes_segments()
    {
        var m = Hl7Message.Parse(Adt);
        m.AddSegment("NTE|1||first note", after: "OBX");
        Assert.Equal("NTE", m.Segments[^1].Name);
        m.AddSegment("PD1|||clinic", after: "PID");
        Assert.Equal("PD1", m.Segments[3].Name);
        Assert.Equal(2, m.RemoveSegments("OBX"));
        Assert.Equal(0, m.Count("OBX"));
        Assert.Throws<ArgumentException>(() => m.RemoveSegments("MSH"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("PID|1||x")]
    [InlineData("MSH|^^\\&|a")]
    public void Rejects_text_that_is_not_hl7(string text)
    {
        Assert.Throws<Hl7ParseException>(() => Hl7Message.Parse(text));
        Assert.False(Hl7Message.TryParse(text, out _, out var error));
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("PID-0")]
    [InlineData("PID[0]-1")]
    [InlineData("PID-5..1")]
    [InlineData("P-5")]
    public void Rejects_invalid_paths(string path) => Assert.Throws<FormatException>(() => Hl7Path.Parse(path));

    [Fact]
    public void Builds_an_ack_that_mirrors_the_original()
    {
        var original = Hl7Message.Parse(Adt);
        var ack = Acknowledgement.Create(original, AckCode.Error, "Unknown ward ICU");
        Assert.Equal("ACK^A01^ACK", ack.Get("MSH-9"));
        Assert.Equal("EMR", ack.Get("MSH-3"));                 // sender and receiver swapped
        Assert.Equal("HIS", ack.Get("MSH-5"));
        Assert.Equal("AE", ack.Get("MSA-1"));
        Assert.Equal("MSG0001", ack.Get("MSA-2"));
        Assert.Equal("Unknown ward ICU", ack.Get("ERR-8"));
        Assert.Equal(("AE", "Unknown ward ICU"), Acknowledgement.Read(ack.ToString()));
        Assert.Null(Acknowledgement.Read("not hl7"));
        Assert.Equal("AR", Acknowledgement.Read(Acknowledgement.CreateForUnparseable(AckCode.Reject, "bad"))!.Value.Code);
    }

    [Fact]
    public async Task Mllp_reads_frames_ignoring_noise_and_rejects_oversized_frames()
    {
        var enc = System.Text.Encoding.UTF8;
        var bytes = new List<byte>();
        bytes.AddRange("noise"u8.ToArray());
        bytes.AddRange(Mllp.Frame("MSH|first\r", enc));
        bytes.AddRange(Mllp.Frame("MSH|second\r", enc));
        using var stream = new MemoryStream([.. bytes]);
        Assert.Equal("MSH|first\r", await Mllp.ReadAsync(stream, enc, 1000, CancellationToken.None));
        Assert.Equal("MSH|second\r", await Mllp.ReadAsync(stream, enc, 1000, CancellationToken.None));
        Assert.Null(await Mllp.ReadAsync(stream, enc, 1000, CancellationToken.None));

        using var big = new MemoryStream(Mllp.Frame(new string('x', 100), enc));
        await Assert.ThrowsAsync<InvalidDataException>(() => Mllp.ReadAsync(big, enc, 50, CancellationToken.None));
    }
}
