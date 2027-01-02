using Switchboard.Channels;
using Switchboard.Hl7;
using Switchboard.Migration;
using Switchboard.Scripting;

namespace Switchboard.Tests;

/// <summary>DateUtil, XmlUtil and JsonUtil, for scripts written against Mirth's helpers.</summary>
public sealed class UtilityScriptTests
{
    [Theory]
    [InlineData("yyyyMMddHHmmss", "20270102143005")]
    [InlineData("dd/MM/yyyy HH:mm", "02/01/2027 14:30")]
    [InlineData("yyyy-MM-dd'T'HH:mm:ss.SSSZ", "2027-01-02T14:30:05.250+0300")]
    [InlineData("EEE, d MMM yy h:mm a", "Sat, 2 Jan 27 2:30 PM")]
    [InlineData("'at' HH 'o''clock'", "at 14 o'clock")]
    [InlineData("d", "2")]
    public void Java_patterns_format_as_in_mirth(string pattern, string expected)
    {
        var value = new DateTimeOffset(2027, 1, 2, 14, 30, 5, 250, TimeSpan.FromHours(3));
        Assert.Equal(expected, new DateUtilScript().FormatDate(pattern, value));
    }

    [Fact]
    public void Dates_convert_between_patterns_and_unknown_letters_are_refused()
    {
        var dates = new DateUtilScript();
        Assert.Equal("2027-01-02", dates.ConvertDate("yyyyMMdd", "yyyy-MM-dd", "20270102"));
        Assert.Equal(new DateTime(2027, 1, 2, 14, 30, 0), dates.GetDate("yyyyMMddHHmm", "202701021430"));
        Assert.Throws<FormatException>(() => dates.ConvertDate("yyyyMMdd", "yyyy-MM-dd", "2027-01-02"));
        Assert.Throws<FormatException>(() => dates.GetCurrentDate("yyyy-ww"));
    }

    [Fact]
    public void Xml_and_json_helpers_indent_and_escape()
    {
        var xml = new XmlUtilScript();
        Assert.Equal("<order>\n  <mrn>N100</mrn>\n</order>", xml.PrettyPrint("<order><mrn>N100</mrn></order>").Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.Equal("a &lt; b &amp; &quot;c&quot;", xml.Encode("a < b & \"c\""));
        Assert.Equal("a < b & \"c\"", xml.Decode("a &lt; b &amp; &quot;c&quot;"));

        var json = new JsonUtilScript();
        Assert.Equal("{\n  \"mrn\": \"N100\"\n}", json.PrettyPrint("{\"mrn\":\"N100\"}").Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.Equal("line\\none \\\"quoted\\\"", json.Escape("line\none \"quoted\""));
    }

    [Fact]
    public async Task Scripts_reach_the_helpers_under_their_mirth_names()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("utils", destinations: Samples.Capture()) with
        {
            Transformer =
            [
                new ScriptStep
                {
                    Code = """
                        msg.set('ZUT-1', DateUtil.convertDate('yyyyMMdd', 'dd.MM.yyyy', msg.get('PID-7')));
                        msg.set('ZUT-2', XmlUtil.encode('<b>'));
                        msg.set('ZUT-3', JsonUtil.escape('"x"'));
                        """,
                },
            ],
        });

        var r = await t.SendAsync("utils", Samples.Adt());
        var m = Hl7Message.Parse((await t.Store.GetAsync(r.MessageId, CancellationToken.None))!.Transformed!);
        Assert.Equal("01.01.1980", m.Get("ZUT-1"));
        Assert.Equal("&lt;b&gt;", m.Get("ZUT-2"));
        Assert.Equal("\\\"x\\\"", m.Get("ZUT-3"));
    }

    [Fact]
    public void The_importer_flags_only_members_the_helpers_lack()
    {
        Assert.Empty(E4xRewriter.FindMirthApis("var d = DateUtil.getCurrentDate('yyyyMMdd'); var x = XmlUtil.prettyPrint(s); JsonUtil.prettyPrint(j);"));
        Assert.Equal(["XmlUtil.toJson", "DateUtil.getDateInstance"], E4xRewriter.FindMirthApis("XmlUtil.toJson(s); DateUtil.getDateInstance('x');"));
    }
}
