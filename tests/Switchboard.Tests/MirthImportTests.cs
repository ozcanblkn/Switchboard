using Switchboard.Channels;
using Switchboard.Migration;
using Switchboard.Pipeline;

namespace Switchboard.Tests;

/// <summary>The importer against hand-written, synthetic Mirth exports (see Fixtures/) and small inline channels.</summary>
public sealed class MirthImportTests
{
    // the file reader fixture uses windows-1254, which .NET knows only with the code page provider the server registers
    static MirthImportTests() => System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

    internal static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static readonly Lazy<MirthImportResult> Adt = new(() => MirthImporter.Import(Fixture("mirth-adt-channel.xml")));
    private static readonly Lazy<MirthImportResult> Server = new(() => MirthImporter.Import(Fixture("mirth-server-export.xml")));

    private static ImportedChannel AdtChannel => Adt.Value.Channels.Single();
    private static ChannelDefinition AdtDefinition => AdtChannel.Definition!;
    private static ImportedChannel ServerChannel(string id) => Server.Value.Channels.Single(c => c.Id == id);

    private static ImportFinding Finding(ImportedChannel channel, FindingLevel level, string element, string text) =>
        Assert.Single(channel.Findings, f => f.Level == level && f.Element == element && f.Message.Contains(text, StringComparison.Ordinal));

    // ---------------------------------------------------------------- single channel export

    [Fact]
    public void Single_channel_export_keeps_name_description_and_state()
    {
        Assert.Equal("north-adt-inbound", AdtChannel.Id);
        Assert.Equal("6a1f0c52-3b7e-4d1a-9c55-0f4e2b7d9a11", AdtChannel.MirthId);
        Assert.Equal("NORTH ADT Inbound", AdtDefinition.Name);
        Assert.Equal("Admissions from the NORTH patient administration system.", AdtDefinition.Description);
        Assert.True(AdtDefinition.Enabled);
        Assert.Equal(DataType.Hl7v2, AdtDefinition.DataType);
        Assert.Empty(Adt.Value.Findings);
    }

    [Fact]
    public void Tcp_listener_in_mllp_mode_becomes_an_mllp_source()
    {
        var source = Assert.IsType<MllpSource>(AdtDefinition.Source);
        Assert.Equal(6681, source.Port);
        Assert.Equal("0.0.0.0", source.Host);
        Assert.Equal("iso-8859-1", source.Encoding);
        Assert.Equal(20, source.MaxConnections);
        Assert.Equal(ResponseMode.AfterProcessing, source.Response);
        Assert.Null(source.RespondFrom);
    }

    [Fact]
    public void Rule_builder_rules_become_declarative_filter_rules()
    {
        var filter = AdtDefinition.Filter!;
        Assert.Equal(FilterMode.All, filter.Mode);
        var declarative = filter.Rules.Where(r => r.Op != FilterOperator.Script)
            .Select(r => (r.Name, r.Field, r.Op, r.Value, Values: r.Values is null ? null : string.Join(",", r.Values), r.Negate));
        Assert.Equal(
        [
            ("ADT only", "MSH-9.1", FilterOperator.Equals, "ADT", null, false),
            ("Admit, transfer, update", "MSH-9.2", FilterOperator.In, null, "A01,A02,A08", false),
            ("Has MRN", "PID-3.1", FilterOperator.Exists, null, null, false),
            ("Not a test patient", "PID-5.1", FilterOperator.Contains, "TEST", null, true),
            ("Not from the training ward", "PV1-3.1", FilterOperator.NotEquals, "TRAIN", null, false),
            ("No merge marker", "MRG-1.1", FilterOperator.NotExists, null, null, false),
            ("Inpatient wards", "PV1-2", FilterOperator.Contains, "I", null, false),
        ], declarative);
    }

    [Fact]
    public void Rules_on_other_expressions_become_script_rules_and_disabled_rules_are_dropped()
    {
        var rule = AdtDefinition.Filter!.Rules.Single(r => r.Op == FilterOperator.Script);
        Assert.Equal("Known facility", rule.Name);
        Assert.Equal("var value = String($('facility'));\nreturn ['NORTH'].some(function (v) { return value == v; });", rule.Script);
        Finding(AdtChannel, FindingLevel.Info, "source filter rule 8 'Known facility'", "converted to a script rule");

        Assert.DoesNotContain(AdtDefinition.Filter.Rules, r => r.Name == "Old rule");
        Finding(AdtChannel, FindingLevel.Info, "source filter rule 9 'Old rule'", "disabled in Mirth");
    }

    [Fact]
    public void Mapper_and_message_builder_steps_become_declarative_steps()
    {
        var steps = AdtDefinition.Transformer;

        var toMap = Assert.IsType<ToMapStep>(steps[0]);
        Assert.Equal(("Keep MRN", "mrn", "PID-3.1", "channel"), (toMap.Name, toMap.Key, toMap.Field, toMap.Map));

        // a default value needs code: the mapper becomes a script that writes to the right map
        var withDefault = Assert.IsType<ScriptStep>(steps[1]);
        Assert.Equal("Ward or unknown", withDefault.Name);
        Assert.Contains("var value = msg.get('PV1-3.1');", withDefault.Code, StringComparison.Ordinal);
        Assert.Contains("value = 'UNKNOWN';", withDefault.Code, StringComparison.Ordinal);
        Assert.EndsWith("globalChannelMap.put('ward', value);", withDefault.Code, StringComparison.Ordinal);

        var set = Assert.IsType<SetStep>(steps[2]);
        Assert.Equal(("Receiving application", "MSH-5", "EMR"), (set.Name, set.Field, set.Value));

        var copy = Assert.IsType<CopyStep>(steps[3]);
        Assert.Equal(("Copy ward", "PV1-3.1", "PV1-3.9"), (copy.Name, copy.From, copy.To));

        // replacements on the field itself: one replace step, still disabled like in Mirth
        var replace = Assert.IsType<ReplaceStep>(steps[4]);
        Assert.Equal(("Strip dashes from phone", "PID-13.1", "-", "", false), (replace.Name, replace.Field, replace.Pattern, replace.Replacement, replace.Enabled));

        var fromMap = Assert.IsType<SetStep>(steps[5]);
        Assert.Equal(("PV1-7.1", "${attending}"), (fromMap.Field, fromMap.Value));
    }

    [Fact]
    public void JavaScript_steps_are_rewritten_and_remaining_e4x_is_listed()
    {
        var script = Assert.IsType<ScriptStep>(AdtDefinition.Transformer[6]);
        Assert.Equal("Normalise sex and notes", script.Name);
        Assert.Contains("var sex = msg.get('PID-8');", script.Code, StringComparison.Ordinal);
        Assert.Contains("msg.set('PID-8', 'F');", script.Code, StringComparison.Ordinal);
        Assert.Contains("channelMap.put('sex', sex);", script.Code, StringComparison.Ordinal);
        Assert.Contains("i < msg.count('OBX')", script.Code, StringComparison.Ordinal);
        Assert.Contains("msg.get('OBX[' + (i + 1) + ']-3.1')", script.Code, StringComparison.Ordinal);
        Assert.Contains("for each (var nte in msg.NTE)", script.Code, StringComparison.Ordinal);

        const string element = "source transformer step 7 'Normalise sex and notes'";
        Finding(AdtChannel, FindingLevel.Info, element, "5 E4X expressions were rewritten");
        Finding(AdtChannel, FindingLevel.Manual, element, "line 10: for each (var nte in msg.NTE)");
    }

    [Fact]
    public void Unsupported_step_types_are_left_out_with_a_manual_finding()
    {
        Assert.Equal(7, AdtDefinition.Transformer.Count);
        Finding(AdtChannel, FindingLevel.Manual, "source transformer step 8 'Legacy XSLT'", "XsltStep step type is not supported");
    }

    [Fact]
    public void Tcp_sender_becomes_mllp_with_queue_timeout_and_response_transformer()
    {
        var emr = Assert.IsType<MllpDestination>(AdtDefinition.Destinations[0]);
        Assert.Equal(("EMR", "emr.north.example", 6670), (emr.Name, emr.Host, emr.Port));
        Assert.True(emr.RequireAck);
        Assert.True(emr.KeepConnectionOpen);
        Assert.Equal(20, emr.TimeoutSeconds);
        Assert.Equal(new QueueSettings { Mode = QueueMode.OnFailure, RetryIntervalSeconds = 15, MaxRetries = 0 }, emr.Queue);
        var ack = Assert.IsType<ToMapStep>(Assert.Single(emr.ResponseTransformer));
        Assert.Equal(("emrAck", "MSA-1", "response"), (ack.Key, ack.Field, ack.Map));
    }

    [Fact]
    public void Http_sender_keeps_method_headers_and_translates_velocity_variables()
    {
        var http = Assert.IsType<HttpDestination>(AdtDefinition.Destinations[1]);
        Assert.Equal("https://index.north.example/api/patients/${mrn}?at=${date:yyyyMMddHHmmss}", http.Url);
        Assert.Equal("PUT", http.Method);
        Assert.Equal("application/json", http.ContentType);
        Assert.Equal("switchboard-import", http.Headers["X-Source"]);
        Assert.Equal("${channelId}", http.Headers["X-Channel"]);
        Assert.Equal(45, http.TimeoutSeconds);
        Assert.Equal(QueueMode.Always, http.Queue.Mode);
        Assert.Equal(30, http.Queue.RetryIntervalSeconds);
        Assert.Equal(DataType.Json, http.OutboundDataType);

        var rule = Assert.Single(http.Filter!.Rules);
        Assert.Equal(FilterOperator.Script, rule.Op);
        Assert.StartsWith("var event = msg.get('MSH-9.2');", rule.Script, StringComparison.Ordinal);
    }

    [Fact]
    public void File_writer_becomes_a_file_destination_and_keeps_being_disabled()
    {
        var file = Assert.IsType<FileDestination>(AdtDefinition.Destinations[2]);
        Assert.False(file.Enabled);
        Assert.Equal("/var/north/audit", file.Directory);
        Assert.Equal("${date:yyyyMMdd}-${messageId}.hl7", file.FileName);
        Assert.True(file.Append);
        Assert.Equal(QueueMode.Never, file.Queue.Mode);
    }

    [Fact]
    public void JavaScript_writer_becomes_a_script_destination_and_retries_go_through_the_queue()
    {
        var script = Assert.IsType<ScriptDestination>(AdtDefinition.Destinations[3]);
        Assert.Equal("var bed = msg.get('PV1-3.3');\nglobalChannelMap.put('lastBed', bed);\nreturn 'bed ' + bed;", script.Code);
        // two retries without a queue are three attempts in all
        Assert.Equal(new QueueSettings { Mode = QueueMode.OnFailure, RetryIntervalSeconds = 5, MaxRetries = 3 }, script.Queue);
        Finding(AdtChannel, FindingLevel.Info, "destination 'Bed board' (JavaScript Writer)", "3 attempts in all");
    }

    [Fact]
    public void Channel_scripts_are_copied_empty_ones_dropped_and_mirth_apis_flagged()
    {
        Assert.Null(AdtDefinition.Preprocessor);
        Assert.Null(AdtDefinition.Postprocessor);
        Assert.Equal("globalChannelMap.remove('deployedAt');", AdtDefinition.UndeployScript);
        Assert.Contains("DatabaseConnectionFactory.createDatabaseConnection", AdtDefinition.DeployScript, StringComparison.Ordinal);
        Finding(AdtChannel, FindingLevel.Manual, "deploy script", "Uses DatabaseConnectionFactory, which");
    }

    [Fact]
    public void Custom_metadata_columns_and_pruning_are_kept()
    {
        var column = Assert.Single(AdtDefinition.Metadata);
        Assert.Equal(("mrn", "${mrn}"), (column.Name, column.Field));
        Assert.Equal(45, AdtDefinition.Storage.RetainDays);
        Assert.True(AdtDefinition.Storage.StoreContent);
        Assert.Equal(15, AdtDefinition.Storage.RetainContentDays);
        Assert.True(AdtDefinition.Storage.KeepErrors);
        Finding(AdtChannel, FindingLevel.Info, "storage", "archived this channel's messages");
    }

    [Fact]
    public void The_validator_catches_what_the_rewrite_could_not_fix()
    {
        var errors = MirthImportReport.Validate([AdtDefinition], [])[AdtDefinition.Id];

        Assert.Equal("transformer[6].code: Line 10: Unexpected identifier 'each'", Assert.Single(errors));
    }

    // ---------------------------------------------------------------- server export

    [Fact]
    public void Server_export_converts_every_channel_once_and_reports_what_is_left()
    {
        Assert.Equal(["lab-results-router", "lab-archive", "outbox-poller", "inbound-files", "sftp-pickup", "census-poller", "imaging-gateway"],
            Server.Value.Channels.Select(c => c.Id));
        Assert.Contains(Server.Value.Findings, f => f.Element == "configuration map" && f.Level == FindingLevel.Info);
        Assert.Equal("lis.north.example", Assert.Single(Server.Value.Configuration, e => e.Key == "labHost").Value);
    }

    [Fact]
    public void Code_template_libraries_become_template_files_with_e4x_rewritten()
    {
        var template = Assert.Single(Server.Value.Templates);
        Assert.Equal("north-helpers", template.Name);
        Assert.Contains("function formatMrn(mrn) { return 'N' + mrn; }", template.Code, StringComparison.Ordinal);
        Assert.Contains("return msg.get('PID-5.1');", template.Code, StringComparison.Ordinal);
        Assert.DoesNotContain("logger.info", template.Code, StringComparison.Ordinal);
        Assert.Null(Switchboard.Scripting.ScriptHost.Validate(template.Code));

        var findings = Server.Value.Findings;
        Assert.Contains(findings, f => f.Element == "code template library 'North helpers'" && f.Message.Contains("2 templates went to templates/north-helpers.js", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Element == "code templates" && f.Message.Contains("1 code snippet was left out", StringComparison.Ordinal));
        Assert.DoesNotContain(findings, f => f.Level == FindingLevel.Manual && f.Element.StartsWith("code template", StringComparison.Ordinal));
    }

    [Fact]
    public void Error_alerts_become_rules_and_what_does_not_map_is_reported()
    {
        var rule = Assert.Single(Server.Value.Alerts);
        Assert.Equal(("lab-errors", "Lab errors", Switchboard.Alerts.AlertCondition.Error), (rule.Id, rule.Name, rule.Condition));
        Assert.Equal(["lab-results-router"], rule.Channels);
        Assert.Equal([new Switchboard.Alerts.EmailAction("lab-oncall@north.example.org"), new Switchboard.Alerts.ChannelAction("lab-archive")], rule.Actions);

        var findings = Server.Value.Findings;
        Assert.Contains(findings, f => f.Element == "alert 'Lab errors'" && f.Level == FindingLevel.Warning && f.Message.Contains("DESTINATION_CONNECTOR", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Element == "alert 'Lab errors'" && f.Level == FindingLevel.Manual && f.Message.Contains("2c1d0a00-1111-4111-8111-0000000000ee", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Element == "alert 'Lab errors'" && f.Level == FindingLevel.Manual && f.Message.Contains("Mirth user nightshift", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Element == "alert 'Lab errors'" && f.Message.Contains("custom subject", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Element == "alert 'Throughput'" && f.Level == FindingLevel.Manual && f.Message.Contains("com.example.CustomTrigger", StringComparison.Ordinal));
        Assert.Empty(Switchboard.Alerts.AlertJson.Validate(new Switchboard.Alerts.AlertFile { Alerts = Server.Value.Alerts }, Server.Value.Channels.Select(c => c.Id), smtpConfigured: true));
    }

    [Fact]
    public void Http_listener_becomes_an_http_source_responding_from_a_destination()
    {
        var channel = ServerChannel("lab-results-router");
        var source = Assert.IsType<HttpSource>(channel.Definition!.Source);
        Assert.Equal("lab/results", source.Path);
        Assert.Equal("application/hl7-v2", source.ResponseContentType);
        Assert.Equal("Results table", source.RespondFrom);
        Assert.Equal(8090, source.Port);
        Finding(channel, FindingLevel.Info, "source (HTTP Listener)", "port 8090 of its own at /lab/results");
        Finding(channel, FindingLevel.Manual, "source (HTTP Listener)", "Basic authentication with credentials that are not in the export");
        Assert.Null(source.Username);
        Assert.Equal(FilterMode.Any, channel.Definition.Filter!.Mode);
    }

    [Fact]
    public void Channel_writer_targets_are_resolved_within_the_export()
    {
        var channel = ServerChannel("lab-results-router");
        var destinations = channel.Definition!.Destinations;
        Assert.Equal(["To archive", "Results table", "Critical e-mail", "Research feed", "Legacy SOAP"], destinations.Select(d => d.Name));

        Assert.Equal("lab-archive", Assert.IsType<ChannelDestination>(destinations[0]).ChannelId);
        Assert.Equal(QueueMode.Always, destinations[0].Queue.Mode);

        var unknown = Assert.IsType<ChannelDestination>(destinations[3]);
        Assert.Equal("9f9f9f9f-2222-4222-8222-000000000099", unknown.ChannelId);
        Finding(channel, FindingLevel.Manual, "destination 'Research feed' (Channel Writer)", "is not in this export");
        Finding(channel, FindingLevel.Warning, "destination 'Research feed' (Channel Writer)", "map variables");
    }

    [Fact]
    public void Web_service_sender_becomes_a_soap_destination()
    {
        var channel = ServerChannel("lab-results-router");
        var soap = Assert.IsType<SoapDestination>(channel.Definition!.Destinations[4]);
        const string element = "destination 'Legacy SOAP' (Web Service Sender)";

        Assert.Equal("http://soap.north.example/lab", soap.Url);
        Assert.Equal(SoapVersion.Soap11, soap.Version);
        Assert.Equal("urn:north:lab:submitResult", soap.SoapAction);
        // inside CDATA Mirth's raw message stays raw
        Assert.Contains("<lab:mrn>${mrn}</lab:mrn><lab:hl7><![CDATA[${messageXml}]]></lab:hl7>", soap.Body, StringComparison.Ordinal);
        Assert.Equal(SoapAuthentication.Basic, soap.Authentication);
        Assert.Equal(("lab-ws", "${env:LAB_RESULTS_ROUTER_DEST_LEGACY_SOAP_PASSWORD}"), (soap.Username, soap.Password));
        Assert.Equal("NORTH", soap.Headers["X-Site"]);
        Assert.Equal(15, soap.TimeoutSeconds);
        Finding(channel, FindingLevel.Warning, element, "took the service address from the WSDL");
        Assert.DoesNotContain(channel.Findings, f => f.Element == element && f.Level == FindingLevel.Manual);
    }

    [Fact]
    public void Web_service_sender_escapes_the_message_outside_cdata_and_reads_the_version_from_the_envelope()
    {
        const string envelope = "&lt;s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\"&gt;&lt;s:Body&gt;&lt;send&gt;${message.encodedData}&lt;/send&gt;&lt;/s:Body&gt;&lt;/s:Envelope&gt;";
        var destination = $"""
            <connector><metaDataId>1</metaDataId><name>EMR</name>
              <properties><destinationConnectorProperties><queueEnabled>false</queueEnabled></destinationConnectorProperties>
                <locationURI>https://emr.north.example/ws</locationURI><envelope>{envelope}</envelope><useMtom>true</useMtom><oneWay>true</oneWay></properties>
              <transportName>Web Service Sender</transportName><enabled>true</enabled></connector>
            """;
        var channel = One(Channel("WS out", "Channel Reader", "", destination));
        var soap = Assert.IsType<SoapDestination>(channel.Definition!.Destinations.Single());

        Assert.Equal("https://emr.north.example/ws", soap.Url);
        Assert.Equal(SoapVersion.Soap12, soap.Version);
        Assert.Contains("<send>${message}</send>", soap.Body, StringComparison.Ordinal);
        Assert.Equal(SoapAuthentication.None, soap.Authentication);
        Finding(channel, FindingLevel.Warning, "destination 'EMR' (Web Service Sender)", "attachments");
        Finding(channel, FindingLevel.Info, "destination 'EMR' (Web Service Sender)", "one-way");
        Assert.Empty(ChannelValidator.Validate(channel.Definition, []));
    }

    [Fact]
    public void Web_service_listener_becomes_a_soap_source_compatible_with_mirth_clients()
    {
        var properties = $"""
            <pluginProperties/>
            <listenerConnectorProperties><host>0.0.0.0</host><port>8081</port></listenerConnectorProperties>
            <sourceConnectorProperties><responseVariable>d1</responseVariable><respondAfterProcessing>true</respondAfterProcessing></sourceConnectorProperties>
            <className>com.mirth.connect.connectors.ws.DefaultAcceptMessage</className>
            <serviceName>NorthAdt</serviceName>
            <soapBinding>SOAP12HTTP</soapBinding>
            <usernames><string>north</string><string>south</string></usernames>
            <passwords><string>pw1</string><string>pw2</string></passwords>
            """;
        var channel = One(Channel("WS in", "Web Service Listener", properties, ScriptDestination("Reply")));
        var soap = Assert.IsType<SoapSource>(channel.Definition!.Source);
        const string element = "source (Web Service Listener)";

        Assert.Equal(("NorthAdt", "arg0", "acceptMessage", "http://ws.connectors.connect.mirth.com/"), (soap.Path, soap.MessageElement, soap.Operation, soap.Namespace));
        Assert.Equal(("north", "${env:WS_IN_SOURCE_PASSWORD}"), (soap.Username, soap.Password));
        Assert.Equal("Reply", soap.RespondFrom);
        Finding(channel, FindingLevel.Info, element, "/in/NorthAdt");
        Finding(channel, FindingLevel.Warning, element, "only 'north' was kept");
        Finding(channel, FindingLevel.Info, element, "accepts SOAP 1.1 and 1.2");
        Assert.Empty(ChannelValidator.Validate(channel.Definition, []));
    }

    [Fact]
    public void Http_listener_basic_credentials_status_and_headers_are_converted()
    {
        var properties = """
            <pluginProperties>
              <com.mirth.connect.plugins.httpauth.basic.BasicHttpAuthProperties>
                <authType>BASIC</authType><realm>North</realm>
                <credentials class="linked-hash-map"><entry><string>lab</string><string>pw</string></entry></credentials>
              </com.mirth.connect.plugins.httpauth.basic.BasicHttpAuthProperties>
            </pluginProperties>
            <listenerConnectorProperties><host>0.0.0.0</host><port>8090</port></listenerConnectorProperties>
            <contextPath>/lab</contextPath>
            <responseContentType>application/json</responseContentType>
            <responseStatusCode>${status}</responseStatusCode>
            <responseHeaders class="linked-hash-map"><entry><string>X-Site</string><list><string>NORTH</string></list></entry></responseHeaders>
            """;
        var http = Assert.IsType<HttpSource>(One(Channel("Lab in", "HTTP Listener", properties, ScriptDestination("Out"))).Definition!.Source);

        Assert.Equal((8090, "0.0.0.0", "lab"), (http.Port, http.Host, http.Path));
        Assert.Equal(("lab", "${env:LAB_IN_SOURCE_PASSWORD}"), (http.Username, http.Password));
        Assert.Equal("${status}", http.ResponseStatusCode);
        Assert.Equal("NORTH", http.ResponseHeaders["X-Site"]);
    }

    [Fact]
    public void Http_listener_on_a_variable_port_falls_back_to_the_server_port()
    {
        var properties = """
            <listenerConnectorProperties><host>0.0.0.0</host><port>${labPort}</port></listenerConnectorProperties>
            <contextPath>/lab</contextPath>
            """;
        var channel = One(Channel("Lab in", "HTTP Listener", properties, ScriptDestination("Out")));
        var http = Assert.IsType<HttpSource>(channel.Definition!.Source);
        Assert.Null(http.Port);
        Assert.Equal("lab", http.Path);
        Assert.Contains(channel.Findings, f => f.Level == FindingLevel.Warning && f.Message.Contains("served under /in/lab", StringComparison.Ordinal));
    }

    [Fact]
    public void Database_writer_gets_a_connection_string_named_parameters_and_no_password()
    {
        var channel = ServerChannel("lab-results-router");
        var db = Assert.IsType<DatabaseDestination>(channel.Definition!.Destinations[1]);
        Assert.Equal(DatabaseDriver.SqlServer, db.Driver);
        Assert.Equal("Server=sql01.north.example,1433;Database=LabResults;Application Name=mirth;User Id=lab_writer;Password=${env:LAB_RESULTS_ROUTER_DEST_RESULTS_TABLE_PASSWORD}", db.ConnectionString);
        Assert.Equal("INSERT INTO results (mrn, message_id, body) VALUES (@mrn, @messageId, @p3)", db.Statement);
        Assert.Equal(new Dictionary<string, string> { ["mrn"] = "${mrn}", ["messageId"] = "${messageId}", ["p3"] = "${message.rawData}" }, db.Parameters);
        Assert.Equal(new QueueSettings { Mode = QueueMode.OnFailure, RetryIntervalSeconds = 5, MaxRetries = 4 }, db.Queue);

        Finding(channel, FindingLevel.Manual, "destination 'Results table' (Database Writer)", "${message.rawData} cannot be resolved");
        Finding(channel, FindingLevel.Warning, "destination 'Results table' (Database Writer)", "LAB_RESULTS_ROUTER_DEST_RESULTS_TABLE_PASSWORD");
        Finding(channel, FindingLevel.Info, "destination 'Results table' transformer step 1 'mrn'", "connector map");
        Assert.DoesNotContain("not-a-real-password", Switchboard.Channels.ChannelJson.Serialize(channel.Definition), StringComparison.Ordinal);
    }

    [Fact]
    public void Smtp_sender_becomes_an_smtp_destination()
    {
        var channel = ServerChannel("lab-results-router");
        var smtp = Assert.IsType<SmtpDestination>(channel.Definition!.Destinations[2]);
        Assert.Equal(("smtp.north.example", 587, SmtpSecurity.StartTls), (smtp.Host, smtp.Port, smtp.Security));
        Assert.Equal(("lab-alerts", "${env:LAB_RESULTS_ROUTER_DEST_CRITICAL_E_MAIL_PASSWORD}"), (smtp.Username, smtp.Password));
        Assert.Equal(("switchboard@north.example", "lab-on-call@north.example", "Critical result for ${mrn}"), (smtp.From, smtp.To, smtp.Subject));
        Assert.Null(smtp.Body);
        Assert.Null(smtp.Cc);
        Assert.Equal(5, smtp.TimeoutSeconds);
        Finding(channel, FindingLevel.Warning, "destination 'Critical e-mail' (SMTP Sender)", "BCC");
        Finding(channel, FindingLevel.Info, "destination 'Critical e-mail' (SMTP Sender)", "retried 2 times before queueing");
    }

    [Fact]
    public void Channel_reader_disabled_channel_and_sftp_writer()
    {
        var channel = ServerChannel("lab-archive");
        var definition = channel.Definition!;
        Assert.IsType<ChannelSource>(definition.Source);
        Assert.False(definition.Enabled);
        Assert.False(definition.Storage.StoreContent);

        var sftp = Assert.IsType<SftpDestination>(Assert.Single(definition.Destinations));
        Assert.Equal(("sftp.north.example", 2222, "archiver"), (sftp.Connection.Host, sftp.Connection.Port, sftp.Connection.Username));
        Assert.Equal("${env:LAB_ARCHIVE_DEST_PARTNER_SFTP_PASSWORD}", sftp.Connection.Password);
        Assert.True(sftp.Connection.TrustAnyHostKey);
        Assert.Equal("/archive/lab", sftp.Directory);
        Assert.Equal("${messageId}.hl7", sftp.FileName);

        Finding(channel, FindingLevel.Manual, "destination 'Warehouse' (Database Writer)", "not supported; the destination was left out");
        Finding(channel, FindingLevel.Warning, "destination 'Warehouse' (Database Writer)", "no driver for 'oracle'");
        Assert.Equal(ChannelInitialState.Stopped, definition.InitialState);
        Assert.DoesNotContain(channel.Findings, f => f.Element == "channel");
    }

    [Fact]
    public void Channel_dependencies_become_depends_on_and_missing_ones_are_reported()
    {
        Assert.Equal(["lab-archive"], ServerChannel("lab-results-router").Definition!.DependsOn);
        Assert.Equal(ChannelInitialState.Started, ServerChannel("lab-results-router").Definition!.InitialState);

        var files = ServerChannel("inbound-files");
        Assert.Empty(files.Definition!.DependsOn);
        Finding(files, FindingLevel.Manual, "channel", "2c1d0a00-1111-4111-8111-0000000000ff, which is not in this export");

        // the router routes into the archive, so the archive must come first
        var order = ChannelEngine.DeployOrder(Server.Value.Channels.Select(c => c.Definition).OfType<ChannelDefinition>());
        Assert.True(order.ToList().FindIndex(c => c.Id == "lab-archive") < order.ToList().FindIndex(c => c.Id == "lab-results-router"));
    }

    [Fact]
    public void Database_reader_polls_with_a_converted_update_statement()
    {
        var channel = ServerChannel("outbox-poller");
        var source = Assert.IsType<DatabaseSource>(channel.Definition!.Source);
        Assert.Equal(DatabaseDriver.Postgres, source.Driver);
        Assert.Equal("Database=interface;Host=pg.north.example;Port=5433;SSL Mode=Require;Application Name=mirth;Username=poller;Password=${env:OUTBOX_POLLER_SOURCE_PASSWORD}", source.ConnectionString);
        Assert.Equal("SELECT id, hl7 FROM outbox WHERE sent = false ORDER BY id", source.Query);
        Assert.Equal("UPDATE outbox SET sent = true WHERE id = @id", source.AfterRead);
        Assert.Equal(15, source.PollSeconds);
        // rows arrive as JSON objects, not Mirth's XML
        Assert.Equal(DataType.Json, channel.Definition.DataType);
        Finding(channel, FindingLevel.Warning, "source (Database Reader)", "delivered each row as XML");

        var lis = Assert.IsType<MllpDestination>(Assert.Single(channel.Definition.Destinations));
        Assert.False(lis.RequireAck);
        Assert.Equal(DataType.Hl7v2, lis.OutboundDataType);
        Finding(channel, FindingLevel.Manual, "destination 'To lab system' (TCP Sender)", "custom template (${message.rawData})");
    }

    [Fact]
    public void Local_file_reader_becomes_a_file_source()
    {
        var channel = ServerChannel("inbound-files");
        var source = Assert.IsType<FileSource>(channel.Definition!.Source);
        Assert.Equal(("/var/north/inbound", "*.hl7", 2, 4), (source.Directory, source.Pattern, source.PollSeconds, source.MinAgeSeconds));
        Assert.Equal("/var/north/errors", source.ErrorDirectory);
        Assert.Equal("windows-1254", source.Encoding);
        Assert.True(source.SplitBatch);
        // Mirth left files where they were; deleting them would lose data, so they are moved aside
        Assert.Equal("/var/north/inbound/processed", source.MoveTo);
        Finding(channel, FindingLevel.Warning, "source (File Reader)", "left read files in place");
    }

    [Fact]
    public void Sftp_file_reader_becomes_an_sftp_source_with_key_authentication()
    {
        var channel = ServerChannel("sftp-pickup");
        var source = Assert.IsType<SftpSource>(channel.Definition!.Source);
        Assert.Equal(("partner.north.example", 22, "north"), (source.Connection.Host, source.Connection.Port, source.Connection.Username));
        Assert.Equal("/opt/keys/north_pickup", source.Connection.PrivateKeyPath);
        Assert.Equal("${env:SFTP_PICKUP_SOURCE_KEY_PASSWORD}", source.Connection.PrivateKeyPassphrase);
        Assert.Null(source.Connection.Password);
        Assert.False(source.Connection.TrustAnyHostKey);
        Assert.Equal(("/outgoing", "/outgoing/done", 60, 0), (source.Directory, source.MoveTo, source.PollSeconds, source.MinAgeSeconds));
        Assert.Equal("*", source.Pattern);

        Finding(channel, FindingLevel.Manual, "source (File Reader)", "is a regular expression");
        Finding(channel, FindingLevel.Manual, "source (File Reader)", "hostKeyFingerprint");
        Finding(channel, FindingLevel.Warning, "source (File Reader)", "polled on a schedule (time)");
    }

    [Fact]
    public void JavaScript_reader_becomes_a_script_source()
    {
        var channel = ServerChannel("census-poller");
        var source = Assert.IsType<ScriptSource>(channel.Definition!.Source);
        Assert.Equal(60, source.PollSeconds);
        Assert.StartsWith("var count = globalChannelMap.get('census') || 0;\nglobalChannelMap.put('census', count + 1);", source.Code, StringComparison.Ordinal);
        Assert.Equal(DataType.Raw, channel.Definition.DataType);
    }

    [Fact]
    public void A_source_switchboard_does_not_have_means_no_definition()
    {
        var channel = One(Channel("Queue reader", "JMS Listener", "<destinationName>orders</destinationName>"));
        Assert.Null(channel.Definition);
        Finding(channel, FindingLevel.Manual, "source (JMS Listener)", "was not converted");
    }

    [Fact]
    public void Dicom_listener_in_the_server_export_becomes_a_dicom_source()
    {
        var channel = ServerChannel("imaging-gateway");
        var definition = channel.Definition!;
        var source = Assert.IsType<DicomSource>(definition.Source);
        Assert.Equal((104, "0.0.0.0", ""), (source.Port, source.Host, source.AeTitle));
        Assert.Equal(DataType.Dicom, definition.DataType);
        Finding(channel, FindingLevel.Warning, "channel", "tags.InstitutionName");
        Finding(channel, FindingLevel.Info, "source (DICOM Listener)", "any called AE title");
        Assert.Empty(ChannelValidator.Validate(definition, []));
    }

    [Fact]
    public void Only_the_channel_missing_a_host_key_fails_validation()
    {
        var definitions = Server.Value.Channels.Select(c => c.Definition).OfType<ChannelDefinition>();
        var invalid = MirthImportReport.Validate(definitions, []).Where(v => v.Value.Count > 0).ToList();

        var (id, errors) = Assert.Single(invalid);
        Assert.Equal("sftp-pickup", id);
        Assert.Contains("hostKeyFingerprint is required", Assert.Single(errors), StringComparison.Ordinal);
    }

    [Fact]
    public void The_text_report_lists_findings_by_channel_with_a_summary()
    {
        var definitions = Server.Value.Channels.Select(c => c.Definition).OfType<ChannelDefinition>();
        var report = MirthImportReport.Format(Server.Value, MirthImportReport.Validate(definitions, []));

        Assert.Contains("Lab Results Router  ->  lab-results-router.json", report, StringComparison.Ordinal);
        Assert.Contains("Imaging Gateway  ->  imaging-gateway.json", report, StringComparison.Ordinal);
        Assert.Contains("  info     source (DICOM Listener): ", report, StringComparison.Ordinal);
        Assert.Contains("  invalid  source.connection.hostKeyFingerprint", report, StringComparison.Ordinal);
        Assert.Contains("7 of 7 channels converted", report, StringComparison.Ordinal);
        Assert.Contains("1 channel does not pass validation yet.", report, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- inline channels

    internal static string Channel(string name, string transport, string properties, string destinations = "", string filter = "",
        string transformer = "", string extra = "", string dataType = "HL7V2") => $"""
        <channel version="4.4.0">
          <id>{Guid.NewGuid()}</id>
          <name>{name}</name>
          <sourceConnector version="4.4.0">
            <metaDataId>0</metaDataId>
            <properties>{properties}</properties>
            <transformer><elements>{transformer}</elements><inboundDataType>{dataType}</inboundDataType><outboundDataType>{dataType}</outboundDataType></transformer>
            <filter>{filter}</filter>
            <transportName>{transport}</transportName>
          </sourceConnector>
          <destinationConnectors>{destinations}</destinationConnectors>
          {extra}
        </channel>
        """;

    private static string Listener(int port = 6661, string response = "Auto-generate (Destinations completed)", bool afterProcessing = true) => $"""
        <listenerConnectorProperties><host>0.0.0.0</host><port>{port}</port></listenerConnectorProperties>
        <sourceConnectorProperties><responseVariable>{response}</responseVariable><respondAfterProcessing>{afterProcessing.ToString().ToLowerInvariant()}</respondAfterProcessing></sourceConnectorProperties>
        <transmissionModeProperties><pluginPointName>MLLP</pluginPointName></transmissionModeProperties>
        """;

    private static string ScriptDestination(string name, string queue = "<queueEnabled>false</queueEnabled>", int id = 1, string script = "return 'ok';") => $"""
        <connector>
          <metaDataId>{id}</metaDataId>
          <name>{name}</name>
          <properties><destinationConnectorProperties>{queue}</destinationConnectorProperties><script>{script}</script></properties>
          <transportName>JavaScript Writer</transportName>
          <enabled>true</enabled>
        </connector>
        """;

    internal static ImportedChannel One(string xml) => MirthImporter.Import(xml).Channels.Single();

    [Theory]
    [InlineData("None", true, ResponseMode.None, null)]
    [InlineData("Auto-generate (Before processing)", true, ResponseMode.OnReceive, null)]
    [InlineData("Auto-generate (Destinations completed)", false, ResponseMode.OnReceive, null)]
    [InlineData("Auto-generate (After source transformer)", true, ResponseMode.AfterProcessing, null)]
    [InlineData("Auto-generate (Destinations completed)", true, ResponseMode.AfterProcessing, null)]
    [InlineData("d1", true, ResponseMode.AfterProcessing, "Reply")]
    [InlineData("Postprocessor", true, ResponseMode.AfterProcessing, "postprocessor")]
    public void Response_settings_map_to_response_and_respond_from(string variable, bool afterProcessing, ResponseMode mode, string? respondFrom)
    {
        var channel = One(Channel("Responses", "TCP Listener", Listener(response: variable, afterProcessing: afterProcessing), ScriptDestination("Reply"),
            extra: "<postprocessingScript>return responseMap.get('Reply');</postprocessingScript>"));

        Assert.Equal(mode, channel.Definition!.Source.Response);
        Assert.Equal(respondFrom, channel.Definition.Source.RespondFrom);
    }

    [Fact]
    public void Responding_with_a_response_map_entry_adds_a_postprocessor()
    {
        var channel = One(Channel("Custom reply", "TCP Listener", Listener(response: "customAck"), ScriptDestination("Reply")));

        Assert.Equal("postprocessor", channel.Definition!.Source.RespondFrom);
        Assert.Equal("return responseMap.get('customAck');", channel.Definition.Postprocessor);
        Assert.Empty(ChannelValidator.Validate(channel.Definition, []));
    }

    [Fact]
    public void Hl7_response_generation_settings_become_source_ack()
    {
        const string generation = """
            <inboundProperties class="com.mirth.connect.plugins.datatypes.hl7v2.HL7v2DataTypeProperties" version="4.4.0">
              <responseGenerationProperties class="com.mirth.connect.plugins.datatypes.hl7v2.HL7v2ResponseGenerationProperties" version="4.4.0">
                <segmentDelimiter>\r</segmentDelimiter>
                <successfulACKCode>CA</successfulACKCode>
                <successfulACKMessage></successfulACKMessage>
                <errorACKCode>CE</errorACKCode>
                <errorACKMessage>Processing failed at NORTH</errorACKMessage>
                <rejectedACKCode>CR</rejectedACKCode>
                <rejectedACKMessage>Message Rejected.</rejectedACKMessage>
                <msh15ACKAccept>true</msh15ACKAccept>
                <dateFormat>yyyyMMddHHmmss.SSS</dateFormat>
              </responseGenerationProperties>
            </inboundProperties>
            """;
        var xml = Channel("Enhanced", "TCP Listener", Listener(), ScriptDestination("Out"));
        var index = xml.IndexOf("</outboundDataType></transformer>", StringComparison.Ordinal) + "</outboundDataType>".Length;
        var channel = One(xml.Insert(index, generation));

        Assert.Equal(new AckSettings { AcceptCode = "CA", ErrorCode = "CE", RejectCode = "CR", ErrorText = "Processing failed at NORTH", UseMsh15 = true },
            channel.Definition!.Source.Ack);
        Assert.Empty(ChannelValidator.Validate(channel.Definition, []));

        // Mirth's defaults need nothing in the channel file
        var stock = generation.Replace(">CA<", ">AA<", StringComparison.Ordinal).Replace(">CE<", ">AE<", StringComparison.Ordinal).Replace(">CR<", ">AR<", StringComparison.Ordinal)
            .Replace("Processing failed at NORTH", "An Error Occurred Processing Message.", StringComparison.Ordinal).Replace(">true<", ">false<", StringComparison.Ordinal);
        Assert.Null(One(xml.Insert(index, stock)).Definition!.Source.Ack);
    }

    [Theory]
    [InlineData(false, false, 0, QueueMode.Never, 0)]
    [InlineData(false, false, 4, QueueMode.OnFailure, 5)]
    [InlineData(true, true, 0, QueueMode.OnFailure, 0)]
    [InlineData(true, true, 3, QueueMode.OnFailure, 0)]
    [InlineData(true, false, 0, QueueMode.Always, 0)]
    public void Queue_settings_map_to_queue_mode_and_retries(bool queueEnabled, bool sendFirst, int retries, QueueMode mode, int maxRetries)
    {
        var queue = $"<queueEnabled>{queueEnabled.ToString().ToLowerInvariant()}</queueEnabled><sendFirst>{sendFirst.ToString().ToLowerInvariant()}</sendFirst><retryCount>{retries}</retryCount><retryIntervalMillis>2500</retryIntervalMillis>";
        var destination = One(Channel("Queues", "Channel Reader", "", ScriptDestination("Out", queue))).Definition!.Destinations.Single();

        Assert.Equal(new QueueSettings { Mode = mode, MaxRetries = maxRetries, RetryIntervalSeconds = 3 }, destination.Queue);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Rotating_queues_keep_rotate_only_with_the_queue_on(bool queueEnabled, bool rotate)
    {
        var queue = $"<queueEnabled>{queueEnabled.ToString().ToLowerInvariant()}</queueEnabled><rotate>true</rotate><retryCount>0</retryCount>";
        var channel = One(Channel("Rotating", "Channel Reader", "", ScriptDestination("Out", queue))).Definition!;

        Assert.Equal(rotate, channel.Destinations.Single().Queue.Rotate);
        Assert.Empty(ChannelValidator.Validate(channel, []));
    }

    [Theory]
    [InlineData("HL7V2", DataType.Hl7v2)]
    [InlineData("JSON", DataType.Json)]
    [InlineData("XML", DataType.Xml)]
    [InlineData("RAW", DataType.Raw)]
    [InlineData("DELIMITED", DataType.Delimited)]
    [InlineData("EDI/X12", DataType.X12)]
    [InlineData("DICOM", DataType.Dicom)]
    [InlineData("NCPDP", DataType.Raw)]
    public void Data_types_map_to_the_channel_data_type(string mirth, DataType expected)
    {
        var channel = One(Channel("Types", "Channel Reader", "", ScriptDestination("Out"), dataType: mirth));

        Assert.Equal(expected, channel.Definition!.DataType);
        Assert.Equal(mirth == "NCPDP", channel.Findings.Any(f => f.Level == FindingLevel.Warning && f.Message.Contains("NCPDP", StringComparison.Ordinal)));
    }

    private static string BatchChannel(string transport, string properties, string dataType, string inboundProperties) => $"""
        <channel version="4.4.0">
          <id>{Guid.NewGuid()}</id>
          <name>Batch</name>
          <sourceConnector version="4.4.0">
            <metaDataId>0</metaDataId>
            <properties>{properties}</properties>
            <transformer><elements/><inboundDataType>{dataType}</inboundDataType><outboundDataType>{dataType}</outboundDataType>
              <inboundProperties>{inboundProperties}</inboundProperties></transformer>
            <filter/>
            <transportName>{transport}</transportName>
          </sourceConnector>
          <destinationConnectors>{ScriptDestination("Out")}</destinationConnectors>
        </channel>
        """;

    private const string ProcessBatch = "<sourceConnectorProperties><processBatch>true</processBatch></sourceConnectorProperties>";

    [Fact]
    public void Delimited_data_type_properties_become_delimited_settings_and_record_batches()
    {
        const string inbound = """
            <serializationProperties>
              <columnDelimiter>\t</columnDelimiter><recordDelimiter>\n</recordDelimiter><columnWidths/>
              <quoteToken>&quot;</quoteToken><escapeWithDoubleQuote>true</escapeWithDoubleQuote><quoteEscapeToken>\</quoteEscapeToken>
              <columnNames>mrn,name,ward</columnNames><numberedRows>false</numberedRows><ignoreCR>true</ignoreCR>
            </serializationProperties>
            <batchProperties><splitType>Record</splitType><batchSkipRecords>1</batchSkipRecords><batchScript/></batchProperties>
            """;
        var channel = One(BatchChannel("Channel Reader", ProcessBatch, "DELIMITED", inbound));

        var d = channel.Definition!;
        Assert.Equal(DataType.Delimited, d.DataType);
        Assert.Equal(("\\t", "\\n", "\"", true), (d.Delimited!.ColumnSeparator, d.Delimited.RecordSeparator, d.Delimited.Quote, d.Delimited.Header));
        Assert.Equal(["mrn", "name", "ward"], d.Delimited.ColumnNames);
        Assert.Equal(BatchSplit.Delimited, d.Source.Batch!.Split);
        Assert.Empty(ChannelValidator.Validate(d, []));

        // the settings read a tab-separated file the way Mirth did
        var content = Pipeline.DelimitedContent.Parse("MRN\tNAME\tWARD\nMRN1\tDoe\tICU\n", d.Delimited);
        Assert.Equal("ICU", content.Get("row[1].ward"));
    }

    [Fact]
    public void Fixed_width_delimited_data_and_script_batches_are_left_to_the_user()
    {
        const string inbound = """
            <serializationProperties><columnWidths>10,20</columnWidths></serializationProperties>
            <batchProperties><splitType>JavaScript</splitType><batchScript>return reader.readLine();</batchScript></batchProperties>
            """;
        var channel = One(BatchChannel("Channel Reader", ProcessBatch, "DELIMITED", inbound));

        Assert.Null(channel.Definition!.Delimited);
        Assert.Null(channel.Definition.Source.Batch);
        Finding(channel, FindingLevel.Manual, "delimited data type", "fixed-width");
        Finding(channel, FindingLevel.Manual, "source (Channel Reader)", "JavaScript batch script");
    }

    [Fact]
    public void Hl7_batch_processing_on_a_listener_becomes_an_hl7_batch_split()
    {
        var channel = One(BatchChannel("TCP Listener", Listener().Replace("<sourceConnectorProperties>", "<sourceConnectorProperties><processBatch>true</processBatch>", StringComparison.Ordinal),
            "HL7V2", "<batchProperties><splitType>MSH_Segment</splitType></batchProperties>"));
        Assert.Equal(BatchSplit.Hl7, Assert.IsType<MllpSource>(channel.Definition!.Source).Batch!.Split);
    }

    [Fact]
    public void Mixed_and_or_rules_are_combined_with_and_and_flagged()
    {
        const string filter = """
            <elements>
              <com.mirth.connect.plugins.rulebuilder.RuleBuilderRule><name>a</name><sequenceNumber>0</sequenceNumber><operator>NONE</operator><field>msg['MSH']['MSH.3'].toString()</field><condition>EXISTS</condition><values/></com.mirth.connect.plugins.rulebuilder.RuleBuilderRule>
              <com.mirth.connect.plugins.rulebuilder.RuleBuilderRule><name>b</name><sequenceNumber>1</sequenceNumber><operator>AND</operator><field>msg['MSH']['MSH.4'].toString()</field><condition>EXISTS</condition><values/></com.mirth.connect.plugins.rulebuilder.RuleBuilderRule>
              <com.mirth.connect.plugins.rulebuilder.RuleBuilderRule><name>c</name><sequenceNumber>2</sequenceNumber><operator>OR</operator><field>msg['MSH']['MSH.5'].toString()</field><condition>EXISTS</condition><values/></com.mirth.connect.plugins.rulebuilder.RuleBuilderRule>
            </elements>
            """;
        var channel = One(Channel("Mixed", "Channel Reader", "", ScriptDestination("Out"), filter: filter));

        Assert.Equal(FilterMode.All, channel.Definition!.Filter!.Mode);
        Assert.Equal(3, channel.Definition.Filter.Rules.Count);
        Finding(channel, FindingLevel.Manual, "source filter", "mix AND and OR");
    }

    [Fact]
    public void Rules_with_several_contains_values_become_scripts_and_e4x_script_rules_are_flagged()
    {
        const string filter = """
            <elements>
              <com.mirth.connect.plugins.rulebuilder.RuleBuilderRule><name>Wards</name><sequenceNumber>0</sequenceNumber><operator>NONE</operator><field>msg['PV1']['PV1.3']['PV1.3.1'].toString()</field><condition>CONTAINS</condition><values><string>'ICU'</string><string>'CCU'</string></values></com.mirth.connect.plugins.rulebuilder.RuleBuilderRule>
              <com.mirth.connect.plugins.javascriptrule.JavaScriptRule><name>Has notes</name><sequenceNumber>1</sequenceNumber><operator>AND</operator><script>return msg['NTE'].length() &gt; 0 &amp;&amp; msg.children().length() &gt; 2;</script></com.mirth.connect.plugins.javascriptrule.JavaScriptRule>
            </elements>
            """;
        var channel = One(Channel("Contains", "Channel Reader", "", ScriptDestination("Out"), filter: filter));
        var rules = channel.Definition!.Filter!.Rules;

        Assert.Equal("var value = String(msg.get('PV1-3.1'));\nreturn ['ICU', 'CCU'].some(function (v) { return value.indexOf(v) >= 0; });", rules[0].Script);
        Assert.Equal("return msg.count('NTE') > 0 && msg.children().length() > 2;", rules[1].Script);
        Finding(channel, FindingLevel.Manual, "source filter rule 2 'Has notes'", "line 1: return msg.count('NTE')");
    }

    [Fact]
    public void Message_builder_with_replacements_becomes_set_and_replace_steps()
    {
        const string steps = """
            <com.mirth.connect.plugins.messagebuilder.MessageBuilderStep>
              <name>Facility</name><sequenceNumber>0</sequenceNumber><enabled>true</enabled>
              <messageSegment>msg['MSH']['MSH.4']['MSH.4.1']</messageSegment>
              <mapping>'NORTH-MAIN'</mapping><defaultValue></defaultValue>
              <replacements><org.apache.commons.lang3.tuple.ImmutablePair><left>'-MAIN'</left><right>''</right></org.apache.commons.lang3.tuple.ImmutablePair></replacements>
            </com.mirth.connect.plugins.messagebuilder.MessageBuilderStep>
            <com.mirth.connect.plugins.messagebuilder.MessageBuilderStep>
              <name>Computed</name><sequenceNumber>1</sequenceNumber><enabled>true</enabled>
              <messageSegment>msg['PID']['PID.19']</messageSegment>
              <mapping>formatSsn($('ssn'))</mapping><defaultValue>'000'</defaultValue><replacements/>
            </com.mirth.connect.plugins.messagebuilder.MessageBuilderStep>
            """;
        var transformer = One(Channel("Builder", "Channel Reader", "", ScriptDestination("Out"), transformer: steps)).Definition!.Transformer;

        Assert.Equal(("Facility", "MSH-4.1", "NORTH-MAIN"), (transformer[0].Name, ((SetStep)transformer[0]).Field, ((SetStep)transformer[0]).Value));
        var replace = Assert.IsType<ReplaceStep>(transformer[1]);
        Assert.Equal(("Facility", "MSH-4.1", "-MAIN", ""), (replace.Name, replace.Field, replace.Pattern, replace.Replacement));
        var computed = Assert.IsType<ScriptStep>(transformer[2]);
        Assert.Equal("var value = formatSsn($('ssn'));\nif (value === undefined || value === null || String(value) === '') value = '000';\nmsg.set('PID-19', value);", computed.Code);
    }

    [Theory]
    [InlineData("sftp.north.example/home/north/out", "sftp.north.example", 22, "/home/north/out")]
    [InlineData("sftp.north.example:2022/", "sftp.north.example", 2022, "/")]
    [InlineData("sftp.north.example", "sftp.north.example", 22, ".")]
    public void Sftp_paths_are_absolute_like_the_uri_mirth_builds(string address, string host, int port, string directory)
    {
        var destination = $"""
            <connector>
              <metaDataId>1</metaDataId><name>Partner</name>
              <properties>
                <destinationConnectorProperties><queueEnabled>false</queueEnabled></destinationConnectorProperties>
                <scheme>SFTP</scheme>
                <schemeProperties><hostKeyChecking>no</hostKeyChecking></schemeProperties>
                <host>{address}</host><username>north</username>
              </properties>
              <transportName>File Writer</transportName>
            </connector>
            """;
        var sftp = Assert.IsType<SftpDestination>(One(Channel("Remote", "Channel Reader", "", destination)).Definition!.Destinations.Single());

        Assert.Equal((host, port, directory), (sftp.Connection.Host, sftp.Connection.Port, sftp.Directory));
    }

    [Fact]
    public void Mapper_defaults_apply_before_replacements_as_in_mirth()
    {
        const string steps = """
            <com.mirth.connect.plugins.mapper.MapperStep>
              <name>Ward</name><sequenceNumber>0</sequenceNumber><enabled>true</enabled>
              <variable>ward</variable><mapping>msg['PV1']['PV1.3']['PV1.3.1'].toString()</mapping>
              <defaultValue>'NORTH-UNKNOWN'</defaultValue>
              <replacements><org.apache.commons.lang3.tuple.ImmutablePair><left>'NORTH-'</left><right>''</right></org.apache.commons.lang3.tuple.ImmutablePair></replacements>
              <scope>CHANNEL</scope>
            </com.mirth.connect.plugins.mapper.MapperStep>
            """;
        var step = Assert.IsType<ScriptStep>(One(Channel("Wards", "Channel Reader", "", ScriptDestination("Out"), transformer: steps)).Definition!.Transformer.Single());

        Assert.Equal(
            "var value = msg.get('PV1-3.1');\n" +
            "if (value === undefined || value === null || String(value) === '') value = 'NORTH-UNKNOWN';\n" +
            "value = String(value).replace(new RegExp('NORTH-', 'g'), '');\n" +
            "channelMap.put('ward', value);", step.Code);
    }

    [Fact]
    public void Credentials_in_http_headers_move_to_environment_variables()
    {
        const string destination = """
            <connector>
              <metaDataId>1</metaDataId><name>Registry</name>
              <properties>
                <destinationConnectorProperties><queueEnabled>false</queueEnabled></destinationConnectorProperties>
                <host>https://registry.north.example/hl7</host><method>post</method>
                <headers class="linked-hash-map">
                  <entry><string>Authorization</string><list><string>Basic bm9ydGg6czNjcmV0</string></list></entry>
                  <entry><string>X-Api-Key</string><string>k-12345</string></entry>
                  <entry><string>X-Registry-Token</string><list><string>${registryToken}</string></list></entry>
                  <entry><string>X-Source</string><list><string>north</string></list></entry>
                </headers>
              </properties>
              <transportName>HTTP Sender</transportName>
            </connector>
            """;
        var channel = One(Channel("Registry feed", "Channel Reader", "", destination));
        var http = Assert.IsType<HttpDestination>(channel.Definition!.Destinations.Single());

        Assert.Equal("${env:REGISTRY_FEED_DEST_REGISTRY_AUTHORIZATION}", http.Headers["Authorization"]);
        Assert.Equal("${env:REGISTRY_FEED_DEST_REGISTRY_X_API_KEY}", http.Headers["X-Api-Key"]);
        Assert.Equal("${registryToken}", http.Headers["X-Registry-Token"]);
        Assert.Equal("north", http.Headers["X-Source"]);
        Assert.DoesNotContain("bm9ydGg6czNjcmV0", ChannelJson.Serialize(channel.Definition), StringComparison.Ordinal);
        Assert.DoesNotContain(channel.Findings, f => f.Message.Contains("bm9ydGg6czNjcmV0", StringComparison.Ordinal) || f.Message.Contains("k-12345", StringComparison.Ordinal));
        Finding(channel, FindingLevel.Warning, "destination 'Registry' (HTTP Sender)", "REGISTRY_FEED_DEST_REGISTRY_AUTHORIZATION");
    }

    [Fact]
    public void Filters_and_transformers_from_before_mirth_3_5_are_reported()
    {
        var channel = One(Channel("Old", "Channel Reader", "", ScriptDestination("Out"),
            filter: "<rules><rule><sequenceNumber>0</sequenceNumber></rule></rules>",
            extra: ""));

        Finding(channel, FindingLevel.Manual, "source filter", "before Mirth 3.5");
        Assert.Null(channel.Definition!.Filter);
    }

    [Fact]
    public void Tcp_frame_mode_becomes_custom_or_raw_framing_and_client_mode_is_kept()
    {
        var raw = Listener().Replace("<pluginPointName>MLLP</pluginPointName>", "<pluginPointName>Basic</pluginPointName>", StringComparison.Ordinal);
        var rawSource = Assert.IsType<MllpSource>(One(Channel("Raw TCP", "TCP Listener", raw, ScriptDestination("Out"))).Definition!.Source);
        Assert.Equal(TcpFraming.Raw, rawSource.Framing);

        var framed = Listener().Replace("<pluginPointName>MLLP</pluginPointName>", "<pluginPointName>Basic</pluginPointName><startOfMessageBytes>02</startOfMessageBytes><endOfMessageBytes>03</endOfMessageBytes>", StringComparison.Ordinal);
        var framedSource = Assert.IsType<MllpSource>(One(Channel("Framed", "TCP Listener", framed, ScriptDestination("Out"))).Definition!.Source);
        Assert.Equal((TcpFraming.Custom, "02", "03"), (framedSource.Framing, framedSource.StartBytes, framedSource.EndBytes));

        var odd = Listener().Replace("<pluginPointName>MLLP</pluginPointName>", "<pluginPointName>MLLP</pluginPointName><startOfMessageBytes>0B</startOfMessageBytes><endOfMessageBytes>1C</endOfMessageBytes>", StringComparison.Ordinal);
        Assert.Equal(TcpFraming.Custom, Assert.IsType<MllpSource>(One(Channel("Odd", "TCP Listener", odd, ScriptDestination("Out"))).Definition!.Source).Framing);

        var client = Listener() + "<serverMode>false</serverMode><remoteAddress>hub.north.example</remoteAddress><remotePort>7100</remotePort><reconnectInterval>5000</reconnectInterval>";
        var channel = One(Channel("Pull", "TCP Listener", client, ScriptDestination("Out")));
        var clientSource = Assert.IsType<MllpSource>(channel.Definition!.Source);
        Assert.Equal((TcpMode.Client, "hub.north.example", 7100, 5), (clientSource.Mode, clientSource.Host, clientSource.Port, clientSource.ReconnectSeconds));
        Assert.Empty(ChannelValidator.Validate(channel.Definition, []));
    }

    [Fact]
    public void Tcp_sender_keeps_its_framing_and_the_control_id_check()
    {
        const string destination = """
            <connector>
              <metaDataId>1</metaDataId><name>EMR</name>
              <properties>
                <destinationConnectorProperties><queueEnabled>false</queueEnabled><validateResponse>true</validateResponse></destinationConnectorProperties>
                <transmissionModeProperties><pluginPointName>Basic</pluginPointName><startOfMessageBytes>02</startOfMessageBytes><endOfMessageBytes>03</endOfMessageBytes></transmissionModeProperties>
                <remoteAddress>emr.north.example</remoteAddress><remotePort>7200</remotePort>
              </properties>
              <responseTransformer><inboundProperties><responseValidationProperties><validateMessageControlId>true</validateMessageControlId></responseValidationProperties></inboundProperties></responseTransformer>
              <transportName>TCP Sender</transportName>
            </connector>
            """;
        var sender = Assert.IsType<MllpDestination>(One(Channel("Out", "Channel Reader", "", destination)).Definition!.Destinations.Single());

        Assert.Equal((TcpFraming.Custom, "02", "03", true), (sender.Framing, sender.StartBytes, sender.EndBytes, sender.ValidateControlId));
    }

    [Fact]
    public void Ids_come_from_names_and_are_unique()
    {
        var xml = "<list>" + Channel("ADT Feed", "Channel Reader", "") + Channel("ADT Feed", "Channel Reader", "") + Channel("Çağrı Merkezi / İzmir", "Channel Reader", "") + Channel("!!!", "Channel Reader", "") + "</list>";

        Assert.Equal(["adt-feed", "adt-feed-2", "cagri-merkezi-izmir", "channel"], MirthImporter.Import(xml).Channels.Select(c => c.Id));
        Assert.Equal(new string('a', 60), MirthImporter.Slug(new string('A', 80)));
    }

    [Fact]
    public void A_channel_listed_twice_with_differently_cased_ids_is_imported_once()
    {
        var channel = Channel("ADT Feed", "Channel Reader", "");
        var id = channel[(channel.IndexOf("<id>", StringComparison.Ordinal) + 4)..channel.IndexOf("</id>", StringComparison.Ordinal)];
        var xml = "<list>" + channel + channel.Replace(id, id.ToUpperInvariant(), StringComparison.Ordinal) + "</list>";

        Assert.Equal(["adt-feed"], MirthImporter.Import(xml).Channels.Select(c => c.Id));
    }

    [Fact]
    public void Files_without_channels_or_with_broken_xml_are_rejected()
    {
        Assert.Contains("not valid XML", Assert.Throws<MirthImportException>(() => MirthImporter.Import("<channel>")).Message, StringComparison.Ordinal);
        Assert.Contains("holds no Mirth channel", Assert.Throws<MirthImportException>(() => MirthImporter.Import("<codeTemplateLibrary/>")).Message, StringComparison.Ordinal);
        // external entities are never resolved
        const string entity = "<!DOCTYPE channel [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><channel><name>&x;</name></channel>";
        Assert.Throws<MirthImportException>(() => MirthImporter.Import(entity));
    }

    // ---------------------------------------------------------------- FTP, S3 and SMB file schemes

    private static string FileReader(string scheme, string host, string extra = "", string schemeProperties = "") => $"""
        <pollConnectorProperties><pollingType>INTERVAL</pollingType><pollingFrequency>15000</pollingFrequency></pollConnectorProperties>
        <sourceConnectorProperties><processBatch>true</processBatch></sourceConnectorProperties>
        <scheme>{scheme}</scheme>
        <schemeProperties>{schemeProperties}</schemeProperties>
        <host>{host}</host><fileFilter>*.hl7</fileFilter><regex>false</regex>
        <charsetEncoding>UTF-8</charsetEncoding>
        {extra}
        """;

    private const string MirthMessageIdFile = "${message.messageId}.hl7";

    private static string FileWriter(string name, string scheme, string host, string extra = "", string schemeProperties = "") => $"""
        <connector>
          <metaDataId>1</metaDataId><name>{name}</name>
          <properties>
            <destinationConnectorProperties><queueEnabled>false</queueEnabled></destinationConnectorProperties>
            <scheme>{scheme}</scheme>
            <schemeProperties>{schemeProperties}</schemeProperties>
            <host>{host}</host><outputPattern>{MirthMessageIdFile}</outputPattern>
            {extra}
          </properties>
          <transportName>File Writer</transportName>
        </connector>
        """;

    [Fact]
    public void Ftp_file_reader_becomes_an_ftp_source()
    {
        var channel = One(Channel("Lab Drop", "File Reader", FileReader("FTP", "ftp.north.example:2121/outbound",
            "<username>north</username><password>drop-pass</password><passive>false</passive><afterProcessingAction>MOVE</afterProcessingAction><moveToDirectory>/outbound/done</moveToDirectory>",
            "<initialCommands><string>SITE UMASK 002</string></initialCommands>"), ScriptDestination("Out")));
        var source = Assert.IsType<FtpSource>(channel.Definition!.Source);

        Assert.Equal(("ftp.north.example", 2121, "north"), (source.Connection.Host, source.Connection.Port, source.Connection.Username));
        Assert.Equal("${env:LAB_DROP_SOURCE_PASSWORD}", source.Connection.Password);
        Assert.False(source.Connection.Passive);
        Assert.Equal(FtpSecurity.None, source.Connection.Security);
        Assert.Equal(("/outbound", "/outbound/done", 15), (source.Directory, source.MoveTo, source.PollSeconds));
        Finding(channel, FindingLevel.Warning, "source (File Reader)", "initial FTP commands");
        Finding(channel, FindingLevel.Warning, "source (File Reader)", "connection.security");
        Assert.Empty(ChannelValidator.Validate(channel.Definition, []));
    }

    [Fact]
    public void Ftp_file_writer_becomes_an_ftp_destination_with_the_default_port()
    {
        var channel = One(Channel("Lab Push", "Channel Reader", "", FileWriter("Partner", "FTP", "ftp.north.example/inbound", "<anonymous>true</anonymous><passive>true</passive>")));
        var ftp = Assert.IsType<FtpDestination>(channel.Definition!.Destinations.Single());

        Assert.Equal(("ftp.north.example", 0, "anonymous", null), (ftp.Connection.Host, ftp.Connection.Port, ftp.Connection.Username, ftp.Connection.Password));
        Assert.True(ftp.Connection.Passive);
        Assert.Equal(("/inbound", "${messageId}.hl7"), (ftp.Directory, ftp.FileName));
    }

    [Fact]
    public void S3_file_reader_with_the_default_credential_chain_reads_keys_from_the_environment()
    {
        var channel = One(Channel("Cloud Results", "File Reader", FileReader("S3", "north-results/inbound/lab",
            "<afterProcessingAction>MOVE</afterProcessingAction><moveToDirectory>north-results/processed</moveToDirectory>",
            "<useDefaultCredentialProviderChain>true</useDefaultCredentialProviderChain><region>eu-west-2</region>"), ScriptDestination("Out")));
        var source = Assert.IsType<S3Source>(channel.Definition!.Source);

        Assert.Equal(("north-results", "eu-west-2", null, null), (source.Connection.Bucket, source.Connection.Region, source.Connection.AccessKeyId, source.Connection.SecretAccessKey));
        Assert.Equal(("inbound/lab/", "processed/", "*.hl7"), (source.Prefix, source.MoveTo, source.Pattern));
        Finding(channel, FindingLevel.Warning, "source (File Reader)", "default credential chain");
        Assert.Empty(ChannelValidator.Validate(channel.Definition, []));
    }

    [Fact]
    public void S3_file_writer_keeps_the_access_key_and_moves_the_secret_to_the_environment()
    {
        var channel = One(Channel("Cloud Archive", "Channel Reader", "", FileWriter("Archive", "S3", "north-archive",
            "<username>AKIDNORTHEXAMPLE</username><password>not-the-real-secret</password>", "<useDefaultCredentialProviderChain>false</useDefaultCredentialProviderChain>")));
        var s3 = Assert.IsType<S3Destination>(channel.Definition!.Destinations.Single());

        Assert.Equal(("north-archive", "", "AKIDNORTHEXAMPLE"), (s3.Connection.Bucket, s3.Prefix, s3.Connection.AccessKeyId));
        Assert.Equal("${env:CLOUD_ARCHIVE_DEST_ARCHIVE_PASSWORD}", s3.Connection.SecretAccessKey);
        Assert.DoesNotContain("not-the-real-secret", ChannelJson.Serialize(channel.Definition), StringComparison.Ordinal);
    }

    [Fact]
    public void Smb_becomes_a_unc_path_on_the_file_connectors()
    {
        var reader = One(Channel("Share Pickup", "File Reader", FileReader("SMB", "fileserver.north.example/hl7/in", "<username>NORTH\\svc-hl7</username><password>x</password><afterProcessingAction>DELETE</afterProcessingAction>"), ScriptDestination("Out")));
        var writer = One(Channel("Share Drop", "Channel Reader", "", FileWriter("Share", "SMB", "fileserver.north.example/hl7/out")));

        var source = Assert.IsType<FileSource>(reader.Definition!.Source);
        Assert.Equal(@"\\fileserver.north.example\hl7\in", source.Directory);
        Assert.Null(source.MoveTo);
        Finding(reader, FindingLevel.Warning, "source (File Reader)", "Mirth logged in as 'NORTH\\svc-hl7'");
        Assert.Equal(@"\\fileserver.north.example\hl7\out", Assert.IsType<FileDestination>(writer.Definition!.Destinations.Single()).Directory);
    }

    [Fact]
    public void Webdav_is_still_left_to_the_user()
    {
        var channel = One(Channel("Dav", "File Reader", FileReader("WEBDAV", "dav.north.example/in"), ScriptDestination("Out")));

        Assert.Null(channel.Definition);
        Finding(channel, FindingLevel.Manual, "source (File Reader)", "SFTP, FTP and S3, not WEBDAV");
    }

    // ---------------------------------------------------------------- server settings and pipeline options

    private static string ServerExport(string channels) => $"""
        <serverConfiguration version="4.4.0">
          <channels>{channels}</channels>
          <globalScripts>
            <entry><string>Deploy</string><string>// This script executes once when all channels start up from a redeploy
        // You only have access to the globalMap here to persist data
        return;</string></entry>
            <entry><string>Preprocessor</string><string>return message.replace('WARD-A', 'WARD-B');</string></entry>
            <entry><string>Postprocessor</string><string>globalMap.put('lastHost', $cfg('labHost'));
        return;</string></entry>
          </globalScripts>
          <configurationMap>
            <entry><string>labHost</string><com.mirth.connect.util.ConfigurationProperty><value>lis.north.example.org</value><comment>LIS for NORTH</comment></com.mirth.connect.util.ConfigurationProperty></entry>
            <entry><string>lisPassword</string><com.mirth.connect.util.ConfigurationProperty><value>not-a-real-password</value><comment></comment></com.mirth.connect.util.ConfigurationProperty></entry>
            <entry><string>bad key</string><com.mirth.connect.util.ConfigurationProperty><value>x</value><comment></comment></com.mirth.connect.util.ConfigurationProperty></entry>
          </configurationMap>
        </serverConfiguration>
        """;

    private const string LabSender = """
        <connector>
          <metaDataId>1</metaDataId>
          <name>Lab</name>
          <properties><destinationConnectorProperties><queueEnabled>false</queueEnabled></destinationConnectorProperties><host>http://${labHost}/results</host><method>post</method><content>${message.encodedData}</content></properties>
          <transportName>HTTP Sender</transportName>
          <enabled>true</enabled>
        </connector>
        """;

    [Fact]
    public void The_configuration_map_and_global_scripts_of_a_server_export_are_converted()
    {
        var result = MirthImporter.Import(ServerExport(Channel("Lab out", "TCP Listener", Listener(), LabSender)));

        var entries = result.Configuration.ToDictionary(e => e.Key);
        Assert.Equal(["labHost", "lisPassword"], entries.Keys);
        Assert.Equal("lis.north.example.org", entries["labHost"].Value);
        Assert.Equal("LIS for NORTH", entries["labHost"].Description);
        Assert.Equal("${env:MIRTH_CFG_LISPASSWORD}", entries["lisPassword"].Value);
        Assert.True(entries["lisPassword"].Secret);
        Assert.Contains(result.Findings, f => f.Level == FindingLevel.Warning && f.Message.Contains("MIRTH_CFG_LISPASSWORD", StringComparison.Ordinal));
        Assert.Contains(result.Findings, f => f.Level == FindingLevel.Manual && f.Message.Contains("'bad key'", StringComparison.Ordinal));

        // the deploy script is Mirth's boilerplate and is left out; $cfg works as it is
        Assert.Null(result.GlobalScripts!.Deploy);
        Assert.Equal("return message.replace('WARD-A', 'WARD-B');", result.GlobalScripts.Preprocessor);
        Assert.Contains("$cfg('labHost')", result.GlobalScripts.Postprocessor);
        Assert.DoesNotContain(result.Findings, f => f.Element == "global postprocessor script" && f.Level == FindingLevel.Manual);

        var http = Assert.IsType<HttpDestination>(result.Channels.Single().Definition!.Destinations.Single());
        Assert.Equal("http://${cfg:labHost}/results", http.Url);
    }

    [Fact]
    public void A_channel_export_keeps_unknown_variables_as_they_are()
    {
        var http = Assert.IsType<HttpDestination>(One(Channel("Lab out", "TCP Listener", Listener(), LabSender)).Definition!.Destinations.Single());

        Assert.Equal("http://${labHost}/results", http.Url);
    }

    [Fact]
    public void A_regex_attachment_handler_and_processing_threads_are_converted()
    {
        var properties = Listener().Replace("<sourceConnectorProperties>", "<sourceConnectorProperties><processingThreads>4</processingThreads>", StringComparison.Ordinal);
        var channel = One(Channel("Documents", "TCP Listener", properties, ScriptDestination("Archive"), extra: """
            <properties>
              <attachmentProperties version="4.4.0">
                <type>Regex</type>
                <properties>
                  <entry><string>regex.pattern0</string><string>(?&lt;=\^Base64\^)[A-Za-z0-9+/=]+</string></entry>
                  <entry><string>regex.mimetype0</string><string>application/pdf</string></entry>
                </properties>
              </attachmentProperties>
            </properties>
            """));

        var attachments = channel.Definition!.Attachments!;
        Assert.Equal(AttachmentHandler.Regex, attachments.Type);
        Assert.Equal("(?<=\\^Base64\\^)[A-Za-z0-9+/=]+", attachments.Pattern);
        Assert.Equal("application/pdf", attachments.MimeType);
        Assert.Equal(4, channel.Definition.ProcessingThreads);
        Assert.Empty(ChannelValidator.Validate(channel.Definition, []));
    }

    [Fact]
    public void Attachment_handlers_without_an_equivalent_are_reported()
    {
        var channel = One(Channel("Dicom", "TCP Listener", Listener(), ScriptDestination("Archive"),
            extra: "<properties><attachmentProperties><type>DICOM</type><properties/></attachmentProperties></properties>"));

        Assert.Null(channel.Definition!.Attachments);
        Finding(channel, FindingLevel.Manual, "attachments", "DICOM handler");
    }

    [Fact]
    public void A_destination_that_does_not_reattach_attachments_keeps_that_setting()
    {
        var channel = One(Channel("No reattach", "TCP Listener", Listener(),
            ScriptDestination("Archive", queue: "<queueEnabled>false</queueEnabled><reattachAttachments>false</reattachAttachments>")));

        Assert.False(channel.Definition!.Destinations.Single().Reattach);
    }

    // ---------------------------------------------------------------- DICOM and documents

    private static string Connector(string name, string transport, string properties, int id = 1) => $"""
        <connector>
          <metaDataId>{id}</metaDataId>
          <name>{name}</name>
          <properties><destinationConnectorProperties><queueEnabled>false</queueEnabled></destinationConnectorProperties>{properties}</properties>
          <transportName>{transport}</transportName>
          <enabled>true</enabled>
        </connector>
        """;

    [Fact]
    public void Dicom_listener_and_sender_become_dicom_connectors()
    {
        var channel = One(Channel("Modality router", "DICOM Listener",
            "<listenerConnectorProperties><host>0.0.0.0</host><port>11112</port></listenerConnectorProperties><applicationEntity>NORTH_GW</applicationEntity><tls>notls</tls>",
            Connector("PACS", "DICOM Sender", "<host>pacs.north.example</host><port>104</port><applicationEntity>NORTH_PACS</applicationEntity>"
                + "<localApplicationEntity>NORTH_GW</localApplicationEntity><template>${DICOMMESSAGE}</template><rspTo>45000</rspTo><stgcmt>true</stgcmt><tls>notls</tls>"),
            dataType: "DICOM"));

        var definition = channel.Definition!;
        Assert.Equal(DataType.Dicom, definition.DataType);
        var source = Assert.IsType<DicomSource>(definition.Source);
        Assert.Equal((11112, "NORTH_GW"), (source.Port, source.AeTitle));
        var pacs = Assert.IsType<DicomDestination>(Assert.Single(definition.Destinations));
        Assert.Equal(("pacs.north.example", 104, "NORTH_PACS", "NORTH_GW", 45), (pacs.Host, pacs.Port, pacs.CalledAeTitle, pacs.CallingAeTitle, pacs.TimeoutSeconds));
        Finding(channel, FindingLevel.Warning, "destination 'PACS' (DICOM Sender)", "storage commitment");
        Assert.Empty(ChannelValidator.Validate(definition, []));
    }

    [Fact]
    public void Dicom_tls_and_a_dicom_sender_on_another_data_type_need_manual_work()
    {
        var tls = One(Channel("Secure", "DICOM Listener", "<listenerConnectorProperties><port>2762</port></listenerConnectorProperties><tls>aes</tls>", dataType: "DICOM"));
        Finding(tls, FindingLevel.Manual, "source (DICOM Listener)", "TLS");

        var hl7 = One(Channel("HL7 to PACS", "Channel Reader", "", Connector("PACS", "DICOM Sender", "<host>pacs</host><port>104</port><applicationEntity>PACS</applicationEntity>")));
        Assert.Empty(hl7.Definition!.Destinations);
        Finding(hl7, FindingLevel.Manual, "destination 'PACS' (DICOM Sender)", "cannot build a DICOM object");
    }

    [Fact]
    public void A_listener_on_another_data_type_switches_the_channel_to_dicom()
    {
        var channel = One(Channel("Raw DICOM", "DICOM Listener", "<listenerConnectorProperties><port>11112</port></listenerConnectorProperties>", dataType: "RAW"));

        Assert.Equal(DataType.Dicom, channel.Definition!.DataType);
        Finding(channel, FindingLevel.Warning, "source (DICOM Listener)", "needs the dicom data type");
    }

    [Fact]
    public void Document_writer_becomes_a_document_destination_with_the_html_template()
    {
        var channel = One(Channel("Reports", "Channel Reader", "", Connector("Report", "Document Writer",
            "<host>/srv/reports</host><outputPattern>${message.messageId}.pdf</outputPattern><documentType>pdf</documentType><encrypt>true</encrypt>"
            + "<output>file</output><pageWidth>8.5</pageWidth><pageHeight>11</pageHeight><pageUnit>INCHES</pageUnit>"
            + "<template>&lt;html&gt;&lt;body&gt;&lt;p&gt;${message.encodedData}&lt;/p&gt;&lt;/body&gt;&lt;/html&gt;</template>")));

        var document = Assert.IsType<DocumentDestination>(Assert.Single(channel.Definition!.Destinations));
        Assert.Equal(("/srv/reports", "${messageId}.pdf", DocumentFormat.Pdf, PageSize.Letter), (document.Directory, document.FileName, document.Format, document.PageSize));
        Assert.True(document.HtmlTemplate);
        Assert.Equal("<html><body><p>${message}</p></body></html>", document.Template);
        Finding(channel, FindingLevel.Warning, "destination 'Report' (Document Writer)", "password");
        Assert.Empty(ChannelValidator.Validate(channel.Definition, []));
    }

    [Fact]
    public void Document_writer_rtf_attachments_and_odd_pages_are_reported()
    {
        var channel = One(Channel("Letters", "Channel Reader", "", Connector("Letter", "Document Writer",
            "<host>out</host><documentType>rtf</documentType><output>both</output><pageWidth>148</pageWidth><pageHeight>210</pageHeight><pageUnit>MM</pageUnit>")));

        var document = Assert.IsType<DocumentDestination>(Assert.Single(channel.Definition!.Destinations));
        Assert.Equal((PageSize.A4, null, false), (document.PageSize, document.Template, document.HtmlTemplate));
        Finding(channel, FindingLevel.Warning, "destination 'Letter' (Document Writer)", "RTF");
        Finding(channel, FindingLevel.Warning, "destination 'Letter' (Document Writer)", "'both'");
        Finding(channel, FindingLevel.Warning, "destination 'Letter' (Document Writer)", "148 x 210 mm");
    }
}
