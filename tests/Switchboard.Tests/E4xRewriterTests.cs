using Switchboard.Migration;

namespace Switchboard.Tests;

public sealed class E4xRewriterTests
{
    [Theory]
    [InlineData("msg['PID']['PID.3']['PID.3.1'].toString()", "PID-3.1")]
    [InlineData("msg['PID']['PID.3']['PID.3.1']", "PID-3.1")]
    [InlineData("msg[\"MSH\"][\"MSH.9\"][\"MSH.9.2\"].toString()", "MSH-9.2")]
    [InlineData("msg['PV1']['PV1.2']", "PV1-2")]
    [InlineData("msg['OBX'][1]['OBX.5']['OBX.5.1'].toString()", "OBX[2]-5.1")]
    [InlineData("msg['OBX'][0]['OBX.5'].toString()", "OBX-5")]
    [InlineData("msg['PID']['PID.3'][2]['PID.3.1'].toString()", "PID-3[3].1")]
    [InlineData("msg['PID']['PID.5']['PID.5.1']['PID.5.1.2'].toString()", "PID-5.1.2")]
    [InlineData("  msg['ZPV']['ZPV.1'].toString()  ", "ZPV-1")]
    public void Field_references_become_hl7_paths(string expression, string path) =>
        Assert.Equal(path, E4xRewriter.ToPath(expression));

    [Theory]
    [InlineData("msg['PID']")] // a segment is not a field
    [InlineData("msg['OBX'][i]['OBX.5'].toString()")] // a variable index has no fixed path
    [InlineData("msg['PID']['PID.3']['PID.4.1'].toString()")] // component does not belong to the field
    [InlineData("tmp['PID']['PID.3'].toString()")]
    [InlineData("$('mrn')")]
    [InlineData("msg['PID']['PID.3'].toString() + 'x'")]
    public void Anything_else_is_not_a_path(string expression) => Assert.Null(E4xRewriter.ToPath(expression));

    [Fact]
    public void ToString_reads_assignments_and_lengths_are_rewritten()
    {
        var result = E4xRewriter.Rewrite(
            """
            var family = msg['PID']['PID.5']['PID.5.1'].toString();
            msg['PID']['PID.8'] = 'F';
              msg['PV1']['PV1.3']['PV1.3.1'] = msg['PV1']['PV1.3']['PV1.3.4'].toString(); // ward
            for (var i = 0; i < msg['OBX'].length(); i++) logger.info(msg['OBX'][i]['OBX.5'].toString());
            """);

        Assert.Equal(
            """
            var family = msg.get('PID-5.1');
            msg.set('PID-8', 'F');
              msg.set('PV1-3.1', msg.get('PV1-3.4')); // ward
            for (var i = 0; i < msg.count('OBX'); i++) logger.info(msg.get('OBX[' + (i + 1) + ']-5'));
            """.ReplaceLineEndings("\n"), result.Code);
        Assert.Equal(6, result.Rewrites);
        Assert.Empty(result.E4xLines);
        Assert.Empty(result.MirthApis);
    }

    [Fact]
    public void Dot_access_to_segments_is_rewritten_like_brackets_and_flagged_when_it_cannot_be()
    {
        var result = E4xRewriter.Rewrite(
            """
            var family = msg.PID['PID.5']['PID.5.1'].toString();
            msg.PV1['PV1.3']['PV1.3.1'] = 'ICU';
            var n = msg.OBX.length();
            var pid = msg.PID;
            var ok = msg.get('PID-3.1');
            """);

        Assert.Equal(
            """
            var family = msg.get('PID-5.1');
            msg.set('PV1-3.1', 'ICU');
            var n = msg.count('OBX');
            var pid = msg.PID;
            var ok = msg.get('PID-3.1');
            """.ReplaceLineEndings("\n"), result.Code);
        Assert.Equal(3, result.Rewrites);
        Assert.Equal([4], result.E4xLines.Select(l => l.Line));
        Assert.Equal("PID-5.1", E4xRewriter.ToPath("msg.PID['PID.5']['PID.5.1'].toString()"));
    }

    [Fact]
    public void Map_shortcuts_become_map_calls()
    {
        var result = E4xRewriter.Rewrite("$c('mrn', $('x')); var w = $gc(\"ward\"); $g('n', 1); $r('emr', r); var s = $s('remoteAddress'); var id = UUIDGenerator.getUUID();");

        Assert.Equal("channelMap.put('mrn', $('x')); var w = globalChannelMap.get(\"ward\"); globalMap.put('n', 1); responseMap.put('emr', r); var s = sourceMap.get('remoteAddress'); var id = uuid();", result.Code);
        Assert.Equal(6, result.Rewrites);
    }

    [Fact]
    public void Uncertain_e4x_is_left_alone_and_reported_by_line()
    {
        const string code = """
            var pid = msg['PID'];
            // msg['PID'] in a comment is fine
            for each (var obx in msg.OBX) { }
            var x = new XML('<a/>');
            var seg = msg..OBX;
            var v = msg['PID']['PID.3']['PID.3.1'];
            tmp['MSH']['MSH.3'] = 'SB';
            var n = node.children().length();
            """;
        var result = E4xRewriter.Rewrite(code);

        Assert.Equal(code.ReplaceLineEndings("\n"), result.Code);
        Assert.Equal(0, result.Rewrites);
        Assert.Equal([1, 3, 4, 5, 6, 7, 8], result.E4xLines.Select(l => l.Line));
        Assert.Equal("var pid = msg['PID'];", result.E4xLines[0].Text);
    }

    [Fact]
    public void Assignments_spanning_lines_are_not_rewritten()
    {
        var result = E4xRewriter.Rewrite("msg['PID']['PID.8'] = sex == 'K'\n  ? 'F' : sex;");

        Assert.Contains("msg['PID']['PID.8'] =", result.Code);
        Assert.Single(result.E4xLines);
    }

    [Fact]
    public void Mirth_only_apis_are_named()
    {
        var result = E4xRewriter.Rewrite("""
            var db = DatabaseConnectionFactory.createDatabaseConnection(d, u, n, p);
            var f = FileUtil.read('/x');
            importPackage(Packages.java.io);
            var cfg = $cfg('host') + configurationMap.get('port');
            var secret = $secrets('token');
            var when = new java.util.Date();
            channelMap.put('ok', true);
            """);

        // $cfg and configurationMap read Switchboard's configuration map, so they are not reported
        Assert.Equal(["DatabaseConnectionFactory", "FileUtil", "importPackage", "Packages", "java", "$secrets"], result.MirthApis);
    }

    [Theory]
    [InlineData("'ADT'", "ADT")]
    [InlineData("\"A01\"", "A01")]
    [InlineData("'it\\'s'", "it's")]
    [InlineData("'a\\\\b'", "a\\b")]
    [InlineData("''", "")]
    public void String_literals_are_unquoted(string literal, string value) => Assert.Equal(value, E4xRewriter.StringLiteral(literal));

    [Theory]
    [InlineData("ADT")]
    [InlineData("$('x')")]
    [InlineData("'a' + 'b'")]
    public void Expressions_are_not_string_literals(string expression) => Assert.Null(E4xRewriter.StringLiteral(expression));
}
