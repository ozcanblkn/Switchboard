using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Xml.Linq;
using Switchboard.Channels;
using Switchboard.Connectors;
using Switchboard.Pipeline;
using Switchboard.Storage;

namespace Switchboard.Tests;

/// <summary>A SOAP service that records each call and answers with what the test chooses.</summary>
internal sealed class FakeSoapService(Func<string, HttpResponseMessage> answer) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string Body)> Calls { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = await request.Content!.ReadAsStringAsync(ct);
        lock (Calls) Calls.Add((request, body));
        return answer(body);
    }

    public static HttpResponseMessage Xml(HttpStatusCode status, string xml) =>
        new(status) { Content = new StringContent(xml, Encoding.UTF8, "text/xml") };
}

public sealed class SoapEnvelopeTests
{
    private const string Soap11 = "http://schemas.xmlsoap.org/soap/envelope/";
    private const string Soap12 = "http://www.w3.org/2003/05/soap-envelope";

    private static string Request(string ns, string body) =>
        $"<s:Envelope xmlns:s=\"{ns}\"><s:Header/><s:Body>{body}</s:Body></s:Envelope>";

    [Fact]
    public void A_named_element_gives_its_text_and_carriage_returns_survive()
    {
        var request = Request(Soap11, "<ws:acceptMessage xmlns:ws=\"urn:north\"><arg0>MSH|^~\\&amp;|HIS&#xD;PID|1</arg0></ws:acceptMessage>");

        var read = Soap.ReadRequest(request, "arg0", SoapVersion.Soap11);

        Assert.Equal(SoapVersion.Soap11, read.Version);
        Assert.Equal("MSH|^~\\&|HIS\rPID|1", read.Message);
        Assert.Equal(XName.Get("acceptMessage", "urn:north"), read.Operation);
    }

    [Fact]
    public void Without_a_message_element_the_first_body_element_is_the_message_with_its_namespaces()
    {
        var request = Request(Soap12, "<o:order xmlns:o=\"urn:north:orders\" id=\"7\"><o:item>CBC</o:item></o:order>");

        var read = Soap.ReadRequest(request, null, SoapVersion.Soap11);

        Assert.Equal(SoapVersion.Soap12, read.Version);
        var message = XElement.Parse(read.Message);
        Assert.Equal(XName.Get("order", "urn:north:orders"), message.Name);
        Assert.Equal("CBC", message.Element(XName.Get("item", "urn:north:orders"))!.Value);
    }

    [Fact]
    public void An_element_with_children_gives_the_xml_inside_it()
    {
        var request = Request(Soap11, "<submit xmlns=\"urn:north\"><payload><a>1</a><b>2</b></payload></submit>");

        Assert.Equal("<a xmlns=\"urn:north\">1</a><b xmlns=\"urn:north\">2</b>", Soap.ReadRequest(request, "payload", SoapVersion.Soap11).Message);
    }

    [Theory]
    [InlineData("MSH|not xml", "not well-formed")]
    [InlineData("<order/>", "not a SOAP 1.1 or 1.2 envelope")]
    [InlineData("<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body/></s:Envelope>", "body is empty")]
    [InlineData("<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><x/></s:Body></s:Envelope>", "no <arg0> element")]
    [InlineData("<!DOCTYPE d [<!ENTITY e \"boom\">]><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><arg0>&e;</arg0></s:Body></s:Envelope>", "not well-formed")]
    public void Requests_that_cannot_be_read_are_refused(string body, string reason)
    {
        var ex = Assert.Throws<SoapRequestException>(() => Soap.ReadRequest(body, "arg0", SoapVersion.Soap12));
        Assert.Contains(reason, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_response_wraps_the_text_in_the_operation_response_element()
    {
        var ack = "MSH|^~\\&|EMR\rMSA|AA|1";

        var doc = XDocument.Parse(Soap.Response(SoapVersion.Soap11, XName.Get("acceptMessage", "urn:north"), ack, asXml: false));

        var wrapper = doc.Root!.Element(XName.Get("Body", Soap11))!.Elements().Single();
        Assert.Equal(XName.Get("acceptMessageResponse", "urn:north"), wrapper.Name);
        Assert.Equal(ack, wrapper.Element("return")!.Value);
    }

    [Fact]
    public void An_xml_response_can_go_into_the_body_as_it_is()
    {
        var xml = Soap.Response(SoapVersion.Soap12, XName.Get("submit"), "<result xmlns=\"urn:north\">ok</result>", asXml: true);
        var text = Soap.Response(SoapVersion.Soap12, XName.Get("submit"), "plain", asXml: true);

        Assert.Equal(XName.Get("result", "urn:north"), XDocument.Parse(xml).Root!.Element(XName.Get("Body", Soap12))!.Elements().Single().Name);
        Assert.Equal("plain", XDocument.Parse(text).Root!.Element(XName.Get("Body", Soap12))!.Element("submitResponse")!.Element("return")!.Value);
    }

    [Theory]
    [InlineData(SoapVersion.Soap11, true, "soap:Client", false)]
    [InlineData(SoapVersion.Soap11, false, "soap:Server", true)]
    [InlineData(SoapVersion.Soap12, true, "soap:Sender", false)]
    [InlineData(SoapVersion.Soap12, false, "soap:Receiver", true)]
    public void Faults_read_back_with_their_code_and_whether_to_retry(SoapVersion version, bool sender, string code, bool retryable)
    {
        var fault = Soap.Fault(version, sender, "Channel 'adt' is stopped.", "MSA|AE|1");

        var read = Soap.ReadFault(XDocument.Parse(fault))!;
        Assert.Equal(new Soap.FaultInfo(code, "Channel 'adt' is stopped.", retryable), read);
        Assert.Contains("MSA|AE|1", fault, StringComparison.Ordinal);
        Assert.Equal(version == SoapVersion.Soap12 && sender ? 400 : 500, Soap.FaultStatus(version, sender));
    }

    [Fact]
    public void The_wsdl_describes_the_operation_for_both_versions()
    {
        var wsdl = XDocument.Parse(Soap.Wsdl(new SoapSource { Path = "adt", MessageElement = "hl7", Namespace = "urn:north:adt" }, "https://sb.example.org/in/adt"));
        XNamespace w = "http://schemas.xmlsoap.org/wsdl/";
        XNamespace xs = "http://www.w3.org/2001/XMLSchema";

        Assert.Equal("urn:north:adt", wsdl.Root!.Attribute("targetNamespace")!.Value);
        var request = wsdl.Descendants(xs + "element").First(e => e.Attribute("name")?.Value == "acceptMessage");
        Assert.Equal("hl7", request.Descendants(xs + "element").Single().Attribute("name")!.Value);
        Assert.Equal(["MessageServiceSoap11", "MessageServiceSoap12"], wsdl.Descendants(w + "binding").Select(b => b.Attribute("name")!.Value));
        Assert.All(wsdl.Descendants(w + "port"), p => Assert.Equal("https://sb.example.org/in/adt", p.Elements().Single().Attribute("location")!.Value));
    }
}

public sealed class SoapDestinationTests
{
    private const string Soap11 = "http://schemas.xmlsoap.org/soap/envelope/";
    private const string Soap12 = "http://www.w3.org/2003/05/soap-envelope";
    private static readonly XNamespace Wsse = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";

    private static string Answer(string ns, string body) => $"<soap:Envelope xmlns:soap=\"{ns}\"><soap:Body>{body}</soap:Body></soap:Envelope>";

    private static SoapDestination Destination(SoapVersion version = SoapVersion.Soap11) => new()
    {
        Name = "emr",
        Url = "https://emr.example.org/ws/${MSH-9.1}",
        Version = version,
        SoapAction = "urn:north:submit",
        Body = "<n:submit xmlns:n=\"urn:north\"><n:hl7>${message}</n:hl7><n:mrn>${PID-3.1}</n:mrn></n:submit>",
        Headers = new Dictionary<string, string> { ["X-Trace"] = "${MSH-10}" },
        ResponseElement = "ack",
    };

    [Fact]
    public async Task Sends_a_soap11_envelope_with_the_action_and_stores_the_response_element()
    {
        var service = new FakeSoapService(_ => FakeSoapService.Xml(HttpStatusCode.OK, Answer(Soap11, "<r:submitResponse xmlns:r=\"urn:north\"><ack>MSA|AA|S1</ack></r:submitResponse>")));
        await using var connector = new SoapDestinationConnector(Destination(), new HttpClient(service));

        var result = await connector.SendAsync(Outbound.Adt("S1"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Equal("MSA|AA|S1", result.Response);
        var (request, body) = Assert.Single(service.Calls);
        Assert.Equal("https://emr.example.org/ws/ADT", request.RequestUri!.AbsoluteUri);
        Assert.Equal("text/xml; charset=utf-8", request.Content!.Headers.ContentType!.ToString());
        Assert.Equal("\"urn:north:submit\"", request.Headers.GetValues("SOAPAction").Single());
        Assert.Equal("S1", request.Headers.GetValues("X-Trace").Single());
        var envelope = XDocument.Parse(body).Root!;
        Assert.Equal(XName.Get("Envelope", Soap11), envelope.Name);
        var submit = envelope.Element(XName.Get("Body", Soap11))!.Element(XName.Get("submit", "urn:north"))!;
        // the HL7 message arrives with its carriage returns, not as line feeds
        Assert.Equal(Samples.Adt(controlId: "S1"), submit.Element(XName.Get("hl7", "urn:north"))!.Value);
        Assert.Equal("MRN1", submit.Element(XName.Get("mrn", "urn:north"))!.Value);
    }

    [Fact]
    public async Task Soap12_carries_the_action_in_the_content_type_and_adds_a_username_token()
    {
        Environment.SetEnvironmentVariable("SB_TEST_SOAP_PASSWORD", "n0rth&<pass");
        var service = new FakeSoapService(_ => FakeSoapService.Xml(HttpStatusCode.OK, Answer(Soap12, "<ack>MSA|AA</ack>")));
        await using var connector = new SoapDestinationConnector(Destination(SoapVersion.Soap12) with
        {
            Authentication = SoapAuthentication.UsernameToken, Username = "north", Password = "${env:SB_TEST_SOAP_PASSWORD}",
        }, new HttpClient(service));

        var result = await connector.SendAsync(Outbound.Adt("S2"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        var (request, body) = Assert.Single(service.Calls);
        var type = request.Content!.Headers.ContentType!;
        Assert.Equal("application/soap+xml", type.MediaType);
        Assert.Equal("\"urn:north:submit\"", type.Parameters.Single(p => p.Name == "action").Value);
        Assert.False(request.Headers.Contains("SOAPAction"));
        var header = XDocument.Parse(body).Root!.Element(XName.Get("Header", Soap12))!;
        var token = header.Element(Wsse + "Security")!.Element(Wsse + "UsernameToken")!;
        Assert.Equal("north", token.Element(Wsse + "Username")!.Value);
        Assert.Equal("n0rth&<pass", token.Element(Wsse + "Password")!.Value);
        Assert.EndsWith("#PasswordText", token.Element(Wsse + "Password")!.Attribute("Type")!.Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_whole_envelope_in_the_body_is_sent_in_its_own_version_with_basic_authentication()
    {
        var service = new FakeSoapService(_ => FakeSoapService.Xml(HttpStatusCode.OK, Answer(Soap12, "<done/>")));
        await using var connector = new SoapDestinationConnector(new SoapDestination
        {
            Name = "lab", Url = "https://lab.example.org/ws",
            Body = $"<e:Envelope xmlns:e=\"{Soap12}\"><e:Body><ping>${{MSH-10}}</ping></e:Body></e:Envelope>",
            Header = "<trace xmlns=\"urn:north\">${MSH-10}</trace>",
            Authentication = SoapAuthentication.Basic, Username = "lab", Password = "secret",
        }, new HttpClient(service));

        var result = await connector.SendAsync(Outbound.Adt("S3"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        var (request, body) = Assert.Single(service.Calls);
        Assert.Equal("application/soap+xml", request.Content!.Headers.ContentType!.MediaType);
        Assert.Equal(new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("lab:secret"))), request.Headers.Authorization);
        var envelope = XDocument.Parse(body).Root!;
        Assert.Equal("S3", envelope.Element(XName.Get("Body", Soap12))!.Element("ping")!.Value);
        Assert.Equal("S3", envelope.Element(XName.Get("Header", Soap12))!.Element(XName.Get("trace", "urn:north"))!.Value);
        // without a response element the whole envelope is the response
        Assert.Contains("<done", result.Response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Faults_fail_the_send_and_only_server_faults_are_retried()
    {
        var fault = "<soap:Fault><faultcode>soap:Client</faultcode><faultstring>Unknown patient</faultstring></soap:Fault>";
        var service = new FakeSoapService(_ => FakeSoapService.Xml(HttpStatusCode.InternalServerError, Answer(Soap11, fault)));
        await using var connector = new SoapDestinationConnector(Destination(), new HttpClient(service));
        var client = await connector.SendAsync(Outbound.Adt("F1"), CancellationToken.None);

        var serverFault = fault.Replace("soap:Client", "soap:Server", StringComparison.Ordinal);
        await using var busy = new SoapDestinationConnector(Destination(), new HttpClient(new FakeSoapService(_ => FakeSoapService.Xml(HttpStatusCode.InternalServerError, Answer(Soap11, serverFault)))));
        var server = await busy.SendAsync(Outbound.Adt("F2"), CancellationToken.None);

        await using var html = new SoapDestinationConnector(Destination(), new HttpClient(new FakeSoapService(_ => FakeSoapService.Xml(HttpStatusCode.BadGateway, "<html>proxy error</html>"))));
        var gateway = await html.SendAsync(Outbound.Adt("F3"), CancellationToken.None);

        Assert.False(client.Success);
        Assert.False(client.Retryable);
        Assert.Equal("SOAP fault soap:Client: Unknown patient", client.Error);
        Assert.Contains("Unknown patient", client.Response, StringComparison.Ordinal);
        Assert.True(server.Retryable);
        Assert.Equal("HTTP 502 Bad Gateway", gateway.Error);
        Assert.True(gateway.Retryable);
    }

    [Fact]
    public async Task An_unreadable_client_certificate_keeps_the_message_for_a_retry()
    {
        var service = new FakeSoapService(_ => FakeSoapService.Xml(HttpStatusCode.OK, Answer(Soap11, "<ack/>")));
        await using var connector = new SoapDestinationConnector(Destination() with { ClientCertificatePath = Path.Combine(Path.GetTempPath(), "missing-north.pfx") }, new HttpClient(service));

        var result = await connector.SendAsync(Outbound.Adt("C1"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.Retryable);
        Assert.StartsWith("Could not load the client certificate", result.Error, StringComparison.Ordinal);
        Assert.Empty(service.Calls);
    }

    [Fact]
    public async Task A_missing_response_element_fails_the_send()
    {
        var service = new FakeSoapService(_ => FakeSoapService.Xml(HttpStatusCode.OK, Answer(Soap11, "<other/>")));
        await using var connector = new SoapDestinationConnector(Destination(), new HttpClient(service));

        var result = await connector.SendAsync(Outbound.Adt("M1"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("The response has no <ack> element in its SOAP body.", result.Error);
    }

    [Fact]
    public async Task The_extracted_response_reaches_respond_from_and_the_response_transformer()
    {
        var service = new FakeSoapService(_ => FakeSoapService.Xml(HttpStatusCode.OK, Answer(Soap11, "<r xmlns=\"urn:north\"><ack>ACCEPTED</ack></r>")));
        await using var engine = await TestEngine.CreateAsync(http: new HttpClient(service));
        var channel = Samples.Channel("soap-out", new ChannelSource { RespondFrom = "emr" }, Destination() with
        {
            Queue = new QueueSettings { Mode = QueueMode.Never },
            OutboundDataType = DataType.Raw,
            ResponseTransformer = [new ToMapStep { Key = "emrAck", Field = "text", Map = "channel" }],
        });
        await engine.DeployAsync(channel);

        var result = await engine.SendAsync("soap-out", Samples.Adt(controlId: "R1"));

        Assert.Equal(MessageStatus.Sent, result.Status);
        Assert.Equal("ACCEPTED", result.Response);
        var detail = await engine.Store.GetAsync(result.MessageId, CancellationToken.None);
        Assert.Equal("ACCEPTED", Assert.Single(detail!.Destinations).Response);
        Assert.Equal("ACCEPTED", detail.ChannelMap["emrAck"]?.ToString());
    }
}

public sealed class SoapValidationTests
{
    private static IReadOnlyList<string> Errors(SourceDefinition source, params DestinationDefinition[] destinations) =>
        ChannelValidator.Validate(Samples.Channel("web", source, destinations.Length > 0 ? destinations : [Samples.Capture()]), []);

    private static SoapDestination Soap(string body = "<submit>${message}</submit>") => new() { Name = "emr", Url = "https://emr.example.org/ws", Body = body };

    [Fact]
    public void A_valid_soap_source_and_destination_pass() =>
        Assert.Empty(Errors(new SoapSource { Path = "ws/adt", MessageElement = "arg0", Username = "north", Password = "${env:WS_PASSWORD}" }, Soap()));

    [Theory]
    [InlineData("<submit>${message}", "well-formed XML")]
    [InlineData("", "body is required")]
    public void The_body_must_be_well_formed_xml(string body, string error) =>
        Assert.Contains(Errors(new ChannelSource(), Soap(body)), e => e.Contains(error, StringComparison.Ordinal));

    [Fact]
    public void Destination_settings_are_checked()
    {
        var errors = Errors(new ChannelSource(), Soap() with
        {
            Url = "http://emr.example.org/ws",
            Authentication = SoapAuthentication.UsernameToken,
            ResponseElement = "1bad",
            Headers = new Dictionary<string, string> { ["Bad Header"] = "x" },
            TrustAnyCertificate = true,
        });

        Assert.Contains("destinations[0].username is required with UsernameToken authentication.", errors);
        Assert.Contains("destinations[0].password is required with UsernameToken authentication.", errors);
        Assert.Contains("destinations[0].responseElement '1bad' is not an XML element name.", errors);
        Assert.Contains("destinations[0].headers: 'Bad Header' is not a valid header name.", errors);
        Assert.Contains("destinations[0]: certificate settings only apply to an https URL.", errors);
    }

    [Fact]
    public void Source_settings_are_checked()
    {
        var soap = Errors(new SoapSource { Path = "ws", Operation = "accept message", MessageElement = "a:b", Namespace = "north", Username = "north" });
        Assert.Contains("source.operation 'accept message' is not an XML element name.", soap);
        Assert.Contains("source.messageElement 'a:b' is not an XML element name.", soap);
        Assert.Contains("source.namespace 'north' must be an absolute URI, e.g. urn:north:adt.", soap);
        Assert.Contains("source: set both username and password (or passwordHash) for Basic authentication, or neither.", soap);

        var http = Errors(new HttpSource { Path = "orders", ResponseStatusCode = "700", ResponseHeaders = new Dictionary<string, string> { ["Content-Type"] = "x", ["Location"] = "/o/${id}" } });
        Assert.Contains("source.responseStatusCode '700' must be a status code between 100 and 599, or a ${...} template.", http);
        Assert.Contains("source.responseHeaders: 'Content-Type' is set by the server; use responseContentType.", http);
        Assert.Equal(2, http.Count);
        Assert.Empty(Errors(new HttpSource { Path = "orders", ResponseStatusCode = "${status}" }));
    }

    [Fact]
    public void Http_and_soap_sources_share_the_paths_under_in()
    {
        var existing = Samples.Channel("orders", new HttpSource { Path = "orders" }, Samples.Capture());
        var errors = ChannelValidator.Validate(Samples.Channel("orders-ws", new SoapSource { Path = "/orders/" }, Samples.Capture()), [existing]);

        Assert.Contains("source.path /in/orders is already used by another channel.", errors);
    }

    [Fact]
    public void Soap_settings_round_trip_through_channel_json()
    {
        var channel = Samples.Channel("ws", new SoapSource { Path = "ws", MessageElement = "arg0", FaultOnError = false },
            Soap() with { Version = SoapVersion.Soap12, Authentication = SoapAuthentication.UsernameToken, Username = "u", Password = "p" });

        var json = ChannelJson.Serialize(channel);
        var back = ChannelJson.Deserialize(json);

        Assert.Contains("\"type\": \"soap\"", json, StringComparison.Ordinal);
        Assert.Contains("\"version\": \"soap12\"", json, StringComparison.Ordinal);
        Assert.Contains("\"authentication\": \"usernameToken\"", json, StringComparison.Ordinal);
        Assert.Equal(channel.Source, back.Source);
        Assert.Equal(SoapVersion.Soap12, Assert.IsType<SoapDestination>(back.Destinations.Single()).Version);
    }
}

public sealed class WebSourceServerTests
{
    private const string Soap11 = "http://schemas.xmlsoap.org/soap/envelope/";
    private const string Soap12 = "http://www.w3.org/2003/05/soap-envelope";

    private const string AdtService = """
        {
          "id": "adt-ws",
          "name": "ADT web service",
          "source": { "type": "soap", "path": "ws/adt", "messageElement": "arg0", "username": "north", "password": "ws-pass" },
          "destinations": [
            { "type": "script", "name": "check", "queue": { "mode": "never" },
              "code": "if (msg.get('PID-3.1') == 'BAD') throw new Error('unknown patient'); return 'ok';" }
          ]
        }
        """;

    private const string Orders = """
        {
          "id": "orders-status",
          "name": "Orders with status",
          "dataType": "json",
          "source": { "type": "http", "path": "orders", "respondFrom": "postprocessor",
                      "responseStatusCode": "${httpStatus}", "responseContentType": "${replyType}",
                      "responseHeaders": { "Location": "/orders/${orderId}", "X-Empty": "${nothing}" } },
          "transformer": [{ "type": "toMap", "key": "orderId", "field": "order.id" }],
          "destinations": [{ "type": "script", "name": "store", "code": "return 'stored';" }],
          "postprocessor": "channelMap.put('httpStatus', '201'); channelMap.put('replyType', 'application/json'); return JSON.stringify({ id: channelMap.get('orderId') });"
        }
        """;

    private static async Task<HttpClient> StartAsync(SwitchboardApp app, string id)
    {
        var admin = await app.LoginAsync();
        await app.WaitForAsync(admin, "/api/dashboard", d => d.GetProperty("channels").EnumerateArray()
            .Any(c => c.GetProperty("channel").GetProperty("id").GetString() == id && c.GetProperty("channel").GetProperty("state").GetString() == "started"));
        return app.CreateClient();
    }

    private static HttpRequestMessage Envelope(string ns, string hl7, string? user = "north", string password = "ws-pass")
    {
        var escaped = System.Security.SecurityElement.Escape(hl7)!.Replace("\r", "&#xD;", StringComparison.Ordinal);
        var request = new HttpRequestMessage(HttpMethod.Post, "/in/ws/adt")
        {
            Content = new StringContent($"<s:Envelope xmlns:s=\"{ns}\"><s:Body><ws:acceptMessage xmlns:ws=\"urn:north\"><arg0>{escaped}</arg0></ws:acceptMessage></s:Body></s:Envelope>",
                Encoding.UTF8, ns == Soap12 ? "application/soap+xml" : "text/xml"),
        };
        if (ns == Soap11) request.Headers.Add("SOAPAction", "\"urn:north:accept\"");
        if (user is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        return request;
    }

    [Fact]
    public async Task Soap_listener_answers_with_the_ack_in_a_response_envelope()
    {
        using var app = new SwitchboardApp(("adt-ws", AdtService));
        var client = await StartAsync(app, "adt-ws");

        var res = await client.SendAsync(Envelope(Soap11, Samples.Adt(controlId: "W1")));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/xml", res.Content.Headers.ContentType!.MediaType);
        var body = XDocument.Parse(await res.Content.ReadAsStringAsync()).Root!.Element(XName.Get("Body", Soap11))!;
        var wrapper = body.Element(XName.Get("acceptMessageResponse", "urn:north"))!;
        var ack = Switchboard.Hl7.Hl7Message.Parse(wrapper.Element("return")!.Value);
        Assert.Equal(("AA", "W1"), (ack.Get("MSA-1"), ack.Get("MSA-2")));

        var admin = await app.LoginAsync();
        var page = await admin.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/messages?channel=adt-ws");
        var detail = await admin.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/messages/{page.GetProperty("items")[0].GetProperty("id").GetInt64()}");
        var sourceMap = detail.GetProperty("sourceMap");
        Assert.Equal(("soap", "1.1", "urn:north:accept", "acceptMessage"), (sourceMap.GetProperty("connector").GetString(), sourceMap.GetProperty("soapVersion").GetString(),
            sourceMap.GetProperty("soapAction").GetString(), sourceMap.GetProperty("operation").GetString()));
    }

    [Fact]
    public async Task Soap_listener_returns_faults_for_failed_messages_bad_requests_and_missing_credentials()
    {
        using var app = new SwitchboardApp(("adt-ws", AdtService));
        var client = await StartAsync(app, "adt-ws");

        var failed = await client.SendAsync(Envelope(Soap12, Samples.Adt(controlId: "W2", mrn: "BAD")));
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal("application/soap+xml", failed.Content.Headers.ContentType!.MediaType);
        var fault = Soap.ReadFault(XDocument.Parse(await failed.Content.ReadAsStringAsync()))!;
        Assert.Equal("soap:Receiver", fault.Code);
        Assert.Contains("unknown patient", fault.Reason, StringComparison.Ordinal);

        var bad = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/in/ws/adt")
        {
            Content = new StringContent("MSH|not a soap request", Encoding.UTF8, "application/soap+xml"),
            Headers = { Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("north:ws-pass"))) },
        });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("soap:Sender", Soap.ReadFault(XDocument.Parse(await bad.Content.ReadAsStringAsync()))!.Code);

        var anonymous = await client.SendAsync(Envelope(Soap11, Samples.Adt(), user: null));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.StartsWith("Basic", anonymous.Headers.WwwAuthenticate.Single().Scheme, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Envelope(Soap11, Samples.Adt(), password: "wrong"))).StatusCode);
    }

    [Fact]
    public async Task Soap_listener_serves_its_wsdl()
    {
        using var app = new SwitchboardApp(("adt-ws", AdtService));
        var client = await StartAsync(app, "adt-ws");

        var anonymous = await client.GetAsync("/in/ws/adt?wsdl");
        var request = new HttpRequestMessage(HttpMethod.Get, "/in/ws/adt?wsdl") { Headers = { Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("north:ws-pass"))) } };
        var res = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var wsdl = XDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("urn:switchboard:ws", wsdl.Root!.Attribute("targetNamespace")!.Value);
        Assert.EndsWith("/in/ws/adt", wsdl.Descendants().First(e => e.Name.LocalName == "address").Attribute("location")!.Value, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/in/ws/adt")).StatusCode);
    }

    [Fact]
    public async Task Http_source_takes_status_content_type_and_headers_from_the_processed_message()
    {
        using var app = new SwitchboardApp(("orders-status", Orders));
        var client = await StartAsync(app, "orders-status");

        var res = await client.PostAsync("/in/orders", new StringContent("""{"order":{"id":"O-9"}}""", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        Assert.Equal("application/json", res.Content.Headers.ContentType!.MediaType);
        Assert.Equal("/orders/O-9", res.Headers.Location!.OriginalString);
        Assert.False(res.Headers.Contains("X-Empty"));
        Assert.Equal("""{"id":"O-9"}""", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Http_source_checks_basic_credentials_when_configured()
    {
        const string channel = """
            { "id": "basic-in", "name": "Basic", "dataType": "raw",
              "source": { "type": "http", "path": "basic", "username": "north", "password": "pa:ss" },
              "destinations": [{ "type": "script", "name": "ok", "code": "return 'ok';" }] }
            """;
        using var app = new SwitchboardApp(("basic-in", channel));
        var client = await StartAsync(app, "basic-in");

        var anonymous = await client.PostAsync("/in/basic", new StringContent("hello"));
        var signedIn = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/in/basic")
        {
            Content = new StringContent("hello"),
            Headers = { Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("north:pa:ss"))) },
        });

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
    }
}
