using System.Text.Json.Nodes;
using Switchboard.Channels;
using Switchboard.Hl7;
using Switchboard.Scripting;
using Switchboard.Storage;

namespace Switchboard.Tests;

public class ScriptingTests
{
    [Fact]
    public async Task Filter_scripts_decide_with_a_return_value()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("js-filter", destinations: Samples.Capture()) with
        {
            Filter = new FilterDefinition { Rules = [new FilterRule { Op = FilterOperator.Script, Script = "return msg.get('PV1-3.1') === 'ICU' && msg.count('PID') == 1;" }] },
        });
        Assert.Equal(MessageStatus.Sent, (await t.SendAsync("js-filter", Samples.Adt(ward: "ICU"))).Status);
        Assert.Equal(MessageStatus.Filtered, (await t.SendAsync("js-filter", Samples.Adt(ward: "ER"))).Status);
    }

    [Fact]
    public async Task Transformer_scripts_edit_the_message_use_maps_helpers_and_code_templates()
    {
        await using var t = await TestEngine.CreateAsync();
        t.Engine.Templates.Load(new Dictionary<string, string> { ["names"] = "function initials(n) { return n.split('^').map(function (p) { return p.charAt(0); }).join(''); }" });
        t.Engine.Lookups.Load(new Dictionary<string, string> { ["sites"] = "NORTH,Northfield General" });
        await t.DeployAsync(Samples.Channel("js-tx", destinations: Samples.Capture()) with
        {
            DeployScript = "globalChannelMap.put('facility', 'NF');",
            Transformer =
            [
                new ScriptStep
                {
                    Code = """
                        msg.set('PID-5.1', msg.get('PID-5.1').toUpperCase());
                        msg.set('ZSB-1', initials(msg.get('PID-5')));
                        msg.set('ZSB-2', lookup('sites', msg.get('MSH-4'), 'unknown'));
                        msg.set('ZSB-3', $('facility'));
                        msg.set('ZSB-4', hl7.toIso(msg.get('PID-7')));
                        msg.removeSegment('EVN');
                        msg.addSegment('NTE|1||converted by switchboard', 'PV1');
                        channelMap.put('obxCount', msg.count('OBX'));
                        logger.info('transformed ' + msg.controlId());
                        """,
                },
            ],
        });

        var r = await t.SendAsync("js-tx", Samples.Adt());
        var d = await t.Store.GetAsync(r.MessageId, CancellationToken.None);
        var m = Hl7Message.Parse(d!.Transformed!);
        Assert.Equal("DOE", m.Get("PID-5.1"));
        Assert.Equal("DJ", m.Get("ZSB-1"));
        Assert.Equal("Northfield General", m.Get("ZSB-2"));
        Assert.Equal("NF", m.Get("ZSB-3"));
        Assert.Equal("1980-01-01", m.Get("ZSB-4"));
        Assert.Equal(0, m.Count("EVN"));
        Assert.Equal("NTE", m.Segments[3].Name);
        Assert.Equal(0d, Convert.ToDouble(d.ChannelMap["obxCount"]));
        Assert.Equal("transformed 1", Assert.Single(d.Log).Text);
    }

    [Fact]
    public async Task A_destination_can_emit_json_built_from_hl7_through_tmp()
    {
        await using var t = await TestEngine.CreateAsync();
        var outbox = Path.Combine(t.Directory, "json");
        await t.DeployAsync(Samples.Channel("to-json", destinations: new FileDestination
        {
            Name = "json", Directory = outbox, FileName = "${MSH-10}.json", OutboundDataType = DataType.Json,
            Transformer =
            [
                new ScriptStep
                {
                    Code = """
                        var results = [];
                        for (var i = 1; i <= msg.count('OBX'); i++) {
                          results.push({ code: msg.get('OBX[' + i + ']-3.1'), value: parseFloat(msg.get('OBX[' + i + ']-5')), flag: msg.get('OBX[' + i + ']-8') });
                        }
                        tmp = { mrn: msg.get('PID-3.1'), results: results };
                        """,
                },
            ],
        }));
        await t.SendAsync("to-json", Samples.Oru(controlId: "R1"));
        var json = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(outbox, "R1.json")))!;
        Assert.Equal("MRN1", (string?)json["mrn"]);
        Assert.Equal(95, (double)json["results"]![1]!["value"]!);
        Assert.Equal("L", (string?)json["results"]![1]!["flag"]);
    }

    [Fact]
    public async Task Json_channels_expose_msg_as_a_javascript_object()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("json", destinations: new ScriptDestination { Name = "echo", Code = "return JSON.stringify(msg);" }) with
        {
            DataType = DataType.Json,
            Filter = new FilterDefinition { Rules = [new FilterRule { Field = "patient.mrn", Op = FilterOperator.Exists }] },
            Transformer =
            [
                new ScriptStep { Code = "msg.patient.name = msg.patient.name.toUpperCase(); msg.receivedBy = channelId;" },
                new SetStep { Field = "patient.ids[1]", Value = "${patient.mrn}-X" },
            ],
        });
        var r = await t.SendAsync("json", """{"patient":{"mrn":"M1","name":"jane","ids":["a"]}}""");
        var d = await t.Store.GetAsync(r.MessageId, CancellationToken.None);
        var json = JsonNode.Parse(d!.Destinations[0].Response!)!;
        Assert.Equal("JANE", (string?)json["patient"]!["name"]);
        Assert.Equal("json", (string?)json["receivedBy"]);
        Assert.Equal("M1-X", (string?)json["patient"]!["ids"]![1]);
        Assert.Equal(MessageStatus.Filtered, (await t.SendAsync("json", """{"patient":{}}""")).Status);
    }

    [Fact]
    public async Task Router_sends_into_another_channel_and_returns_its_response()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("lookup-service", destinations: new ScriptDestination { Name = "answer", Code = "return 'bed-' + msg.get('PV1-3.2');" }) with
        {
            Source = new ChannelSource { RespondFrom = "answer" },
        });
        await t.DeployAsync(Samples.Channel("caller", destinations: Samples.Capture()) with
        {
            Transformer = [new ScriptStep { Code = "msg.set('ZBD-1', router.routeMessage('lookup-service', msg));" }],
        });
        var r = await t.SendAsync("caller", Samples.Adt());
        var m = Hl7Message.Parse((await t.Store.GetAsync(r.MessageId, CancellationToken.None))!.Transformed!);
        Assert.Equal("bed-01", m.Get("ZBD-1"));
    }

    [Fact]
    public async Task Script_errors_fail_the_message_with_a_line_number_and_an_AE()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("broken", destinations: Samples.Capture()) with
        {
            Transformer = [new ScriptStep { Name = "enrich", Code = "var x = 1;\nthrow new Error('ward code missing');" }],
        });
        var r = await t.SendAsync("broken", Samples.Adt());
        Assert.Equal(MessageStatus.Error, r.Status);
        Assert.Contains("Step 1 (enrich): Line 2: Error: ward code missing", r.Error);
        Assert.Equal("AE", Acknowledgement.Read(r.Response!)!.Value.Code);
    }

    [Fact]
    public async Task Runaway_scripts_are_stopped_by_the_time_limit()
    {
        await using var t = await TestEngine.CreateAsync(new ScriptLimits { Timeout = TimeSpan.FromMilliseconds(300) });
        await t.DeployAsync(Samples.Channel("loop", destinations: Samples.Capture()) with
        {
            Transformer = [new ScriptStep { Code = "while (true) {}" }],
        });
        var r = await t.SendAsync("loop", Samples.Adt());
        Assert.Equal(MessageStatus.Error, r.Status);
        Assert.Contains("time limit", r.Error);
    }

    [Theory]
    [InlineData("return typeof System === 'undefined' && typeof importNamespace === 'undefined' && typeof require === 'undefined';")]
    [InlineData("try { return msg.GetType() === undefined; } catch (e) { return true; }")]
    public async Task Scripts_have_no_access_to_the_host(string code)
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("sandbox", destinations: Samples.Capture()) with
        {
            Filter = new FilterDefinition { Rules = [new FilterRule { Op = FilterOperator.Script, Script = code }] },
        });
        Assert.Equal(MessageStatus.Sent, (await t.SendAsync("sandbox", Samples.Adt())).Status);
    }

    [Fact]
    public void Syntax_errors_are_reported_before_deploy()
    {
        Assert.Null(ScriptHost.Validate("return 1;"));
        Assert.Contains("Line 2", ScriptHost.Validate("var a = 1;\nvar = ;"));
    }

    [Fact]
    public async Task A_script_source_polls_and_feeds_the_channel()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("generator", new ScriptSource
        {
            PollSeconds = 1,
            Code = """
                var n = (globalChannelMap.get('n') || 0) + 1;
                globalChannelMap.put('n', n);
                return n <= 2 ? ['MSH|^~\\&|GEN|X|||20270101||ADT^A04|G' + n + '|P|2.5\rPID|1||M' + n] : null;
                """,
        }, Samples.Capture()));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        MessagePage page;
        do
        {
            await Task.Delay(200);
            page = await t.Store.SearchAsync(new MessageQuery { ChannelId = "generator" }, CancellationToken.None);
        }
        while (page.Items.Count < 2 && DateTime.UtcNow < deadline);
        Assert.Equal(["G2", "G1"], page.Items.Select(i => i.CorrelationId));
    }
}
