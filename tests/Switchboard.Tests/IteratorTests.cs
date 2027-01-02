using Switchboard.Channels;
using Switchboard.Hl7;
using Switchboard.Migration;
using Switchboard.Pipeline;
using Switchboard.Storage;

namespace Switchboard.Tests;

/// <summary>forEach rules and steps: counting repeats, binding the index, reasons, validation and the Mirth importer.</summary>
public sealed class IteratorTests
{
    private const string Lab =
        "MSH|^~\\&|LAB|NORTH|EMR|NORTH|20270101120000||ORU^R01|L1|P|2.5\r" +
        "PID|1||MRN1^^^NORTH^MR~NHS1^^^NHS^NH||Doe^Jane^Q\r" +
        "OBR|1|ORD1||CBC^Complete blood count\r" +
        "OBX|1|NM|718-7^Hemoglobin^LN||13.2|g/dL|12-16|N|||F\r" +
        "OBX|2|NM|777-3^Platelets^LN||95|10*3/uL|150-400|L|||F\r" +
        "OBX|3|ST|NOTE^Comment||see~next|||N|||F\r";

    [Theory]
    [InlineData("OBX[*]", 3)]
    [InlineData("OBX[*]-5", 3)]
    [InlineData("PID-3[*]", 2)]
    [InlineData("PID-5.*", 3)]
    [InlineData("OBX[3]-5[*]", 2)]
    [InlineData("PID-3[2].*", 5)]
    [InlineData("PID-3.4.*", 1)]
    [InlineData("NTE[*]", 0)]
    [InlineData("NTE-3[*]", 0)]
    [InlineData("OBX[2]-20[*]", 0)]
    public void Hl7_messages_count_segments_repetitions_and_components(string pattern, int expected) =>
        Assert.Equal(expected, Hl7Message.Parse(Lab).CountRepeats(pattern));

    [Fact]
    public void Json_xml_and_delimited_content_count_arrays_node_sets_and_records()
    {
        Assert.Equal(2, MessageContent.Parse("""{"results":[{"code":"a"},{"code":"b"}]}""", DataType.Json).CountRepeats("results[*]"));
        Assert.Equal(0, MessageContent.Parse("""{"results":{}}""", DataType.Json).CountRepeats("results[*]"));
        Assert.Equal(3, MessageContent.Parse("<order><item/><item/><item/></order>", DataType.Xml).CountRepeats("/order/item[*]/code"));
        Assert.Equal(2, MessageContent.Parse("a,b\nc,d\n", DataType.Delimited).CountRepeats("row[*].1"));
        Assert.Throws<InvalidOperationException>(() => MessageContent.Parse("x", DataType.Raw).CountRepeats("x[*]"));
    }

    [Fact]
    public void Placeholders_are_bound_in_paths_and_in_templates_but_nowhere_else()
    {
        var at = Iteration.With(Iteration.With(null, "i", 2), "j", 3);
        Assert.Equal("OBX[2]-5[3]", Iteration.BindPath("OBX[i]-5[j]", at, DataType.Hl7v2));
        Assert.Equal("PID-5.3", Iteration.BindPath("PID-5.j", at, DataType.Hl7v2));
        Assert.Equal("patient.ids[2].j", Iteration.BindPath("patient.ids[i].j", at, DataType.Json)); // .j is a JSON property
        Assert.Equal("${OBX[2]-5} is 2 of [i]", Iteration.BindTemplate("${OBX[i]-5} is ${i} of [i]", at, DataType.Hl7v2));
        Assert.Equal("OBX[*]-5", Iteration.Pattern("OBX[i]-5", "i", DataType.Hl7v2));
        Assert.Equal("PID-5.*", Iteration.Pattern("PID-5.i", "i", DataType.Hl7v2));
        Assert.Null(Iteration.Pattern("OBX[i]-5[i]", "i", DataType.Hl7v2));
        Assert.Null(Iteration.Pattern("OBX-5", "i", DataType.Hl7v2));
    }

    private static async Task<(MessageStatus Status, string? Reason, string? Transformed)> Run(FilterDefinition? filter, IReadOnlyList<TransformStep>? steps = null, string message = Lab, DataType type = DataType.Hl7v2)
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("it", null, Samples.Capture()) with { DataType = type, Filter = filter, Transformer = steps ?? [] });
        var r = await t.SendAsync("it", message);
        var detail = (await t.Store.GetAsync(r.MessageId, CancellationToken.None))!;
        return (r.Status, detail.FilterReason ?? detail.Message.Error, detail.Transformed);
    }

    private static FilterRule ForEach(string field, FilterMode? match, params FilterRule[] rules) =>
        new() { Op = FilterOperator.ForEach, Field = field, Match = match, Rules = rules };

    [Fact]
    public async Task Any_passes_when_one_repeat_passes_and_the_reason_says_how_many_were_checked()
    {
        var abnormal = ForEach("OBX[i]", null, new FilterRule { Field = "OBX[i]-8", Op = FilterOperator.In, Values = ["L", "H"] });
        Assert.Equal(MessageStatus.Sent, (await Run(new FilterDefinition { Rules = [abnormal] })).Status);

        var critical = ForEach("OBX[i]", null, new FilterRule { Field = "OBX[i]-8", Value = "LL" });
        var (status, reason, _) = await Run(new FilterDefinition { Rules = [critical] });
        Assert.Equal(MessageStatus.Filtered, status);
        Assert.Equal("Rule 1 failed: for each OBX[i] (any): no repeat matched (3 checked)", reason);

        var none = ForEach("NTE[i]", null, new FilterRule { Field = "NTE[i]-3", Op = FilterOperator.Exists });
        Assert.Equal("Rule 1 failed: for each NTE[i] (any): NTE[i] has no repeats", (await Run(new FilterDefinition { Rules = [none] })).Reason);
    }

    [Fact]
    public async Task All_fails_on_the_first_repeat_that_fails_and_names_it()
    {
        var final = ForEach("OBX[i]", FilterMode.All, new FilterRule { Field = "OBX[i]-11", Value = "F" });
        Assert.Equal(MessageStatus.Sent, (await Run(new FilterDefinition { Rules = [final] })).Status);

        var numeric = ForEach("OBX[i]", FilterMode.All, new FilterRule { Name = "numeric", Field = "OBX[i]-2", Value = "NM" }) with { Name = "Only numbers" };
        var (status, reason, _) = await Run(new FilterDefinition { Rules = [numeric] });
        Assert.Equal(MessageStatus.Filtered, status);
        Assert.Equal("Rule 1 failed: Only numbers: i=3: rule 1 failed: numeric", reason);

        // no repeats at all: every one of none passed
        var notes = ForEach("NTE[i]", FilterMode.All, new FilterRule { Field = "NTE[i]-3", Op = FilterOperator.Exists });
        Assert.Equal(MessageStatus.Sent, (await Run(new FilterDefinition { Rules = [notes] })).Status);
    }

    [Fact]
    public async Task Nested_iterators_bind_their_own_index_and_scripts_and_templates_see_both()
    {
        // an OBX whose value has a repetition equal to "next", found with an inner loop over OBX-5's repetitions
        var nested = ForEach("OBX[i]", null, new FilterRule
        {
            Op = FilterOperator.ForEach, Field = "OBX[i]-5[j]", Index = "j",
            Rules = [new FilterRule { Field = "OBX[i]-5[j]", Value = "next" }, new FilterRule { Op = FilterOperator.Script, Script = "return i === 3 && j === 2;" }],
        });
        Assert.Equal(MessageStatus.Sent, (await Run(new FilterDefinition { Rules = [nested] })).Status);

        var template = ForEach("OBX[i]", null, new FilterRule { Field = "OBX[i]-1", Value = "${i}" });
        Assert.Equal(MessageStatus.Sent, (await Run(new FilterDefinition { Rules = [template] })).Status);
    }

    [Fact]
    public async Task Negating_an_iterator_rejects_messages_where_any_repeat_matches()
    {
        var noLow = ForEach("OBX[i]", null, new FilterRule { Field = "OBX[i]-8", Value = "L" }) with { Negate = true };
        var (status, reason, _) = await Run(new FilterDefinition { Rules = [noLow] });
        Assert.Equal(MessageStatus.Filtered, status);
        Assert.Equal("Rule 1 failed: not for each OBX[i] (any)", reason);
    }

    [Fact]
    public async Task ForEach_steps_change_every_repeat_and_nest()
    {
        var steps = new TransformStep[]
        {
            new ForEachStep
            {
                Field = "OBX[i]",
                Steps =
                [
                    new SetStep { Field = "OBX[i]-1", Value = "${i}0" },
                    new MapStep { Field = "OBX[i]-8", Table = new Dictionary<string, string> { ["N"] = "normal", ["L"] = "low" } },
                    new ToMapStep { Key = "code${i}", Field = "OBX[i]-3.1" },
                    new ForEachStep { Field = "OBX[i]-3.j", Index = "j", Steps = [new ScriptStep { Code = "if (j === 2) msg.set('OBX[' + i + ']-3.2', msg.get('OBX[' + i + ']-3.2').toUpperCase());" }] },
                ],
            },
            new ForEachStep { Field = "PID-3[i]", Steps = [new CopyStep { From = "PID-3[i].4", To = "PID-3[i].5" }] },
        };
        var (status, _, transformed) = await Run(null, steps);
        Assert.Equal(MessageStatus.Sent, status);
        var m = Hl7Message.Parse(transformed!);
        Assert.Equal(["10", "20", "30"], [m.Get("OBX[1]-1"), m.Get("OBX[2]-1"), m.Get("OBX[3]-1")]);
        Assert.Equal(["normal", "low", "normal"], [m.Get("OBX[1]-8"), m.Get("OBX[2]-8"), m.Get("OBX[3]-8")]);
        Assert.Equal(["HEMOGLOBIN", "PLATELETS", "COMMENT"], [m.Get("OBX[1]-3.2"), m.Get("OBX[2]-3.2"), m.Get("OBX[3]-3.2")]);
        Assert.Equal(["NORTH", "NHS"], [m.Get("PID-3[1].5"), m.Get("PID-3[2].5")]);
    }

    [Fact]
    public async Task A_failing_inner_step_names_the_repeat()
    {
        var steps = new TransformStep[] { new ForEachStep { Field = "OBX[i]", Steps = [new ScriptStep { Code = "if (i === 2) throw new Error('bad result');" }] } };
        var (status, error, _) = await Run(null, steps);
        Assert.Equal(MessageStatus.Error, status);
        Assert.StartsWith("Step 1 (foreach): i=2: Step 1 (script): ", error, StringComparison.Ordinal);
        Assert.Contains("bad result", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Json_indexes_count_from_zero_like_json_paths()
    {
        const string json = """{"results":[{"code":"a","flag":"N"},{"code":"b","flag":"H"}]}""";
        var steps = new TransformStep[] { new ForEachStep { Field = "results[i]", Steps = [new SetStep { Field = "results[i].position", Value = "${i}" }] } };
        var filter = new FilterDefinition { Rules = [ForEach("results[k]", null, new FilterRule { Field = "results[k].flag", Value = "H" }) with { Index = "k" }] };
        var (status, _, transformed) = await Run(filter, steps, json, DataType.Json);
        Assert.Equal(MessageStatus.Sent, status);
        Assert.Equal("""{"results":[{"code":"a","flag":"N","position":"0"},{"code":"b","flag":"H","position":"1"}]}""", transformed);
    }

    [Fact]
    public async Task Xml_node_sets_iterate_by_position()
    {
        const string xml = "<order><item><code>A</code></item><item><code>B</code></item></order>";
        var steps = new TransformStep[] { new ForEachStep { Field = "/order/item[i]", Steps = [new SetStep { Field = "/order/item[i]/code", Value = "${i}-${/order/item[i]/code}" }] } };
        var (_, _, transformed) = await Run(null, steps, xml, DataType.Xml);
        Assert.Equal("<order><item><code>1-A</code></item><item><code>2-B</code></item></order>", transformed);
    }

    private static IReadOnlyList<string> Errors(FilterDefinition? filter = null, IReadOnlyList<TransformStep>? steps = null, DataType type = DataType.Hl7v2) =>
        ChannelValidator.Validate(Samples.Channel("v", null, Samples.Capture()) with { DataType = type, Filter = filter, Transformer = steps ?? [] }, []);

    [Fact]
    public void Validation_checks_the_path_the_index_names_and_what_is_inside()
    {
        Assert.Empty(Errors(new FilterDefinition { Rules = [ForEach("OBX[i]", FilterMode.All, new FilterRule { Field = "OBX[i]-5.1", Op = FilterOperator.Exists })] },
            [new ForEachStep { Field = "PID-3[i]", Steps = [new ForEachStep { Field = "PID-3[i].j", Index = "j", Steps = [new SetStep { Field = "PID-3[i].j", Value = "${j}" }] }] }]));

        Assert.Contains(Errors(new FilterDefinition { Rules = [ForEach("OBX-5", null, new FilterRule { Field = "OBX-5", Op = FilterOperator.Exists })] }),
            e => e.StartsWith("filter.rules[0].field 'OBX-5' must hold the index once", StringComparison.Ordinal));
        Assert.Contains(Errors(new FilterDefinition { Rules = [ForEach("OBX[i]", null)] }), e => e == "filter.rules[0].rules: add at least one rule to check in each repeat.");
        Assert.Contains(Errors(new FilterDefinition { Rules = [ForEach("OBX[i]", null, new FilterRule { Field = "OBX[k]-5", Op = FilterOperator.Exists })] }),
            e => e.StartsWith("filter.rules[0].rules[0].field: 'OBX[k]-5' is not an HL7 path", StringComparison.Ordinal));
        Assert.Contains(Errors(steps: [new ForEachStep { Field = "OBX[i]", Steps = [new ForEachStep { Field = "OBX[i]-5[i]", Steps = [new SetStep { Field = "OBX[i]-5", Value = "" }] }] }]),
            e => e.Contains("transformer[0].steps[0].index 'i' is already the index of an enclosing forEach", StringComparison.Ordinal));
        Assert.Contains(Errors(steps: [new ForEachStep { Field = "OBX[1 x]", Index = "1 x", Steps = [new SetStep { Field = "MSH-5", Value = "" }] }]),
            e => e.StartsWith("transformer[0].index '1 x'", StringComparison.Ordinal));
        Assert.Contains(Errors(steps: [new ForEachStep { Field = "OBX[i]" }]), e => e == "transformer[0].steps: add at least one step to run for each repeat.");
        Assert.Contains(Errors(steps: [new ForEachStep { Field = "ISA[i]", Steps = [new SetStep { Field = "ISA-06", Value = "" }] }], type: DataType.X12),
            e => e.Contains("forEach works on hl7v2, json, dicom, xml and delimited content, not x12", StringComparison.Ordinal));
        Assert.Contains(Errors(new FilterDefinition { Rules = [new FilterRule { Field = "MSH-9.1", Value = "ORU", Index = "i" }] }),
            e => e == "filter.rules[0]: rules, index, match and mode belong to forEach rules.");
        Assert.Contains(Errors(new FilterDefinition { Rules = [ForEach("OBX[i]", null, new FilterRule { Field = "OBX[i]-5", Op = FilterOperator.Exists }) with { Value = "x" }] }),
            e => e.StartsWith("filter.rules[0]: a forEach rule has no value", StringComparison.Ordinal));
    }

    [Fact]
    public void Iterator_rules_and_steps_survive_a_json_round_trip()
    {
        var channel = Samples.Channel("rt", null, Samples.Capture()) with
        {
            Filter = new FilterDefinition { Rules = [ForEach("OBX[i]", FilterMode.All, new FilterRule { Field = "OBX[i]-8", Value = "N" }) with { Mode = FilterMode.Any }] },
            Transformer = [new ForEachStep { Field = "OBX[k]", Index = "k", Steps = [new SetStep { Field = "OBX[k]-1", Value = "${k}" }] }],
        };
        var json = ChannelJson.Serialize(channel);
        Assert.Contains("\"op\": \"forEach\"", json, StringComparison.Ordinal);
        Assert.Contains("\"type\": \"forEach\"", json, StringComparison.Ordinal);
        var back = ChannelJson.Deserialize(json);
        Assert.Equal("OBX[k]-1", ((SetStep)((ForEachStep)back.Transformer[0]).Steps[0]).Field);
        Assert.Equal((FilterMode.All, FilterMode.Any), (back.Filter!.Rules[0].Match, back.Filter.Rules[0].Mode));
        Assert.DoesNotContain("\"match\"", ChannelJson.Serialize(Samples.Channel("plain") with { Filter = new FilterDefinition { Rules = [new FilterRule { Field = "MSH-3", Value = "x" }] } }), StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- Mirth importer

    private const string IteratorFilter = """
        <elements>
          <com.mirth.connect.model.IteratorRule version="3.6.0">
            <name>Any abnormal result</name><sequenceNumber>0</sequenceNumber><enabled>true</enabled><operator>NONE</operator>
            <properties>
              <target>msg['OBX']</target>
              <indexVariable>i</indexVariable>
              <prefixSubstitutions><string>msg['OBX']</string></prefixSubstitutions>
              <children>
                <com.mirth.connect.plugins.rulebuilder.RuleBuilderRule version="3.6.0">
                  <name>Flag</name><sequenceNumber>0-0</sequenceNumber><enabled>true</enabled><operator>NONE</operator>
                  <field>msg['OBX'][i]['OBX.8']['OBX.8.1'].toString()</field><condition>EQUALS</condition><values><string>'L'</string><string>'H'</string></values>
                </com.mirth.connect.plugins.rulebuilder.RuleBuilderRule>
                <com.mirth.connect.plugins.rulebuilder.RuleBuilderRule version="3.6.0">
                  <name>Status</name><sequenceNumber>0-1</sequenceNumber><enabled>true</enabled><operator>AND</operator>
                  <field>msg['OBX']['OBX.11']['OBX.11.1'].toString()</field><condition>EQUALS</condition><values><string>'F'</string></values>
                </com.mirth.connect.plugins.rulebuilder.RuleBuilderRule>
                <com.mirth.connect.plugins.javascriptrule.JavaScriptRule version="3.6.0">
                  <name>Numeric</name><sequenceNumber>0-2</sequenceNumber><enabled>true</enabled><operator>AND</operator>
                  <script>return msg['OBX'][i]['OBX.2']['OBX.2.1'].toString() == 'NM';</script>
                </com.mirth.connect.plugins.javascriptrule.JavaScriptRule>
              </children>
              <intersectIterations>false</intersectIterations>
            </properties>
          </com.mirth.connect.model.IteratorRule>
        </elements>
        """;

    private const string IteratorSteps = """
        <com.mirth.connect.model.IteratorStep version="3.6.0">
          <name>Each result</name><sequenceNumber>0</sequenceNumber><enabled>true</enabled>
          <properties>
            <target>msg['OBX']</target>
            <indexVariable>i</indexVariable>
            <prefixSubstitutions><string>msg['OBX']</string></prefixSubstitutions>
            <children>
              <com.mirth.connect.plugins.messagebuilder.MessageBuilderStep version="3.6.0">
                <name>Units</name><sequenceNumber>0-0</sequenceNumber><enabled>true</enabled>
                <messageSegment>msg['OBX'][i]['OBX.6']['OBX.6.1']</messageSegment><mapping>'UNITS'</mapping><defaultValue></defaultValue><replacements/>
              </com.mirth.connect.plugins.messagebuilder.MessageBuilderStep>
              <com.mirth.connect.model.IteratorStep version="3.6.0">
                <name>Each value</name><sequenceNumber>0-1</sequenceNumber><enabled>true</enabled>
                <properties>
                  <target>msg['OBX'][i]['OBX.5']</target>
                  <indexVariable>j</indexVariable>
                  <prefixSubstitutions><string>msg['OBX'][i]['OBX.5']</string></prefixSubstitutions>
                  <children>
                    <com.mirth.connect.plugins.mapper.MapperStep version="3.6.0">
                      <name>Value</name><sequenceNumber>0-1-0</sequenceNumber><enabled>true</enabled>
                      <variable>value</variable><mapping>msg['OBX'][i]['OBX.5'][j]['OBX.5.1'].toString()</mapping><defaultValue>'none'</defaultValue><replacements/><scope>CHANNEL</scope>
                    </com.mirth.connect.plugins.mapper.MapperStep>
                    <com.mirth.connect.plugins.javascriptstep.JavaScriptStep version="3.6.0">
                      <name>Log</name><sequenceNumber>0-1-1</sequenceNumber><enabled>true</enabled>
                      <script>logger.info('OBX ' + i + ' value ' + j);</script>
                    </com.mirth.connect.plugins.javascriptstep.JavaScriptStep>
                  </children>
                </properties>
              </com.mirth.connect.model.IteratorStep>
            </children>
          </properties>
        </com.mirth.connect.model.IteratorStep>
        """;

    [Fact]
    public void Mirth_iterator_rules_become_forEach_rules()
    {
        var channel = MirthImportTests.One(MirthImportTests.Channel("Results", "Channel Reader", "", filter: IteratorFilter));
        var rule = Assert.Single(channel.Definition!.Filter!.Rules);

        Assert.Equal((FilterOperator.ForEach, "OBX[i]", (string?)null, (FilterMode?)null, "Any abnormal result"), (rule.Op, rule.Field, rule.Index, rule.Match, rule.Name));
        Assert.Equal(("OBX[i]-8.1", FilterOperator.In), (rule.Rules![0].Field, rule.Rules[0].Op));
        Assert.Equal(["L", "H"], rule.Rules[0].Values!);
        // written without the index, the prefix substitution puts it in, as Mirth's editor does
        Assert.Equal("OBX[i]-11.1", rule.Rules[1].Field);
        Assert.Equal("i -= 1; /* Mirth counted iterations from 0 */ return msg.get('OBX[' + (i + 1) + ']-2.1') == 'NM';", rule.Rules[2].Script);
        Assert.DoesNotContain(channel.Findings, f => f.Level == FindingLevel.Manual && f.Element.StartsWith("source filter", StringComparison.Ordinal));
        Assert.Empty(ChannelValidator.Validate(channel.Definition, []));
    }

    [Fact]
    public async Task Converted_iterator_scripts_address_the_same_repeat_as_in_mirth()
    {
        var channel = MirthImportTests.One(MirthImportTests.Channel("Results", "Channel Reader", "", filter: IteratorFilter, transformer: IteratorSteps)).Definition!;
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(channel with { Destinations = [Samples.Capture()] });

        // only OBX 2 is low, final and numeric
        var r = await t.SendAsync(channel.Id, Lab);
        Assert.Equal(MessageStatus.Sent, r.Status);
        var detail = (await t.Store.GetAsync(r.MessageId, CancellationToken.None))!;
        var m = Hl7Message.Parse(detail.Transformed!);
        Assert.Equal(["UNITS", "UNITS", "UNITS"], [m.Get("OBX[1]-6.1"), m.Get("OBX[2]-6.1"), m.Get("OBX[3]-6.1")]);
        Assert.Equal("next", detail.ChannelMap["value"]); // the last value of the last OBX
        Assert.Contains(detail.Log, l => l.Text == "OBX 0 value 0");
        Assert.Contains(detail.Log, l => l.Text == "OBX 2 value 1");

        var normal = await t.SendAsync(channel.Id, Lab.Replace("|L|||F", "|N|||F", StringComparison.Ordinal));
        Assert.Equal(MessageStatus.Filtered, normal.Status);
    }

    [Fact]
    public void Mirth_iterator_steps_become_nested_forEach_steps()
    {
        var steps = MirthImportTests.One(MirthImportTests.Channel("Results", "Channel Reader", "", transformer: IteratorSteps)).Definition!.Transformer;
        var outer = Assert.IsType<ForEachStep>(Assert.Single(steps));

        Assert.Equal(("OBX[i]", (string?)null, "Each result"), (outer.Field, outer.Index, outer.Name));
        Assert.Equal(("OBX[i]-6.1", "UNITS"), (((SetStep)outer.Steps[0]).Field, ((SetStep)outer.Steps[0]).Value));
        var inner = Assert.IsType<ForEachStep>(outer.Steps[1]);
        Assert.Equal(("OBX[i]-5[j]", "j"), (inner.Field, inner.Index));
        Assert.Equal(
            "i -= 1; j -= 1; /* Mirth counted iterations from 0 */ var value = msg.get('OBX[' + (i + 1) + ']-5[' + (j + 1) + '].1');\n" +
            "if (value === undefined || value === null || String(value) === '') value = 'none';\n" +
            "channelMap.put('value', value);", ((ScriptStep)inner.Steps[0]).Code);
        Assert.Equal("i -= 1; j -= 1; /* Mirth counted iterations from 0 */ logger.info('OBX ' + i + ' value ' + j);", ((ScriptStep)inner.Steps[1]).Code);
    }

    [Fact]
    public void Iterators_the_path_api_cannot_address_are_reported()
    {
        var xml = IteratorSteps.Replace("<target>msg['OBX']</target>", "<target>msg..OBX</target>", StringComparison.Ordinal);
        var channel = MirthImportTests.One(MirthImportTests.Channel("Results", "Channel Reader", "", transformer: xml));
        Assert.Empty(channel.Definition!.Transformer);
        Assert.Contains(channel.Findings, f => f.Level == FindingLevel.Manual && f.Element == "source transformer step 1 'Each result'" && f.Message.Contains("is not a segment or field", StringComparison.Ordinal));

        var json = MirthImportTests.One(MirthImportTests.Channel("Results", "Channel Reader", "", transformer: IteratorSteps, dataType: "JSON"));
        Assert.Contains(json.Findings, f => f.Level == FindingLevel.Manual && f.Message.Contains("works on E4X", StringComparison.Ordinal));
    }
}
