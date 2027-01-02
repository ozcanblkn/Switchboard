using System.Text.Json.Nodes;
using Switchboard.Channels;

namespace Switchboard.Tests;

/// <summary>The HL7 v2 to FHIR R4 mappings in samples/config/templates/fhir.js, run through a real channel.</summary>
public class FhirTemplateTests
{
    private const string Adt =
        "MSH|^~\\&|HIS|NORTH|EMR|NORTH|20270101120000||ADT^A01|A1|P|2.5\r" +
        "EVN|A01|20270101120000\r" +
        "PID|1||MRN100001^^^NORTH^MR~79512345678^^^TR^NI||Kaya^Elif^Nur||19850312|F|||Ataturk Cd 5^^Izmir^^35000^TR||5551234567\r" +
        "PV1|1|I|ICU^04^B||||||||||||||||V7788^^^NORTH|||||||||||||||||||||||||20270101113000\r";

    private const string Oru =
        "MSH|^~\\&|LAB|NORTH|EMR|NORTH|20270101120000||ORU^R01|R1|P|2.5\r" +
        "PID|1||MRN100001^^^NORTH^MR||Kaya^Elif\r" +
        "OBR|1|ORD1|FIL9|CBC^Complete blood count|||20270101100000||||||||||||||20270101110000|||F\r" +
        "OBX|1|NM|718-7^Hemoglobin^LN||13.2|g/dL|12-16|N|||F\r" +
        "OBX|2|NM|777-3^Platelets^LN||45|10*3/uL|150-400|LL|||F\r" +
        "OBX|3|ST|8251-1^Comment^LN||Sample slightly haemolysed||||||P\r";

    private static string FhirTemplate()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "samples", "config", "templates", "fhir.js"))) dir = dir.Parent;
        return File.ReadAllText(Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("samples/config not found."), "samples", "config", "templates", "fhir.js"));
    }

    private static async Task<JsonNode> Convert(string message, string call)
    {
        await using var t = await TestEngine.CreateAsync();
        t.Engine.Templates.Load(new Dictionary<string, string> { ["fhir"] = FhirTemplate() });
        await t.DeployAsync(Samples.Channel("fhir", destinations: new ScriptDestination { Name = "out", Code = $"return JSON.stringify({call});" }));
        var r = await t.SendAsync("fhir", message);
        var d = await t.Store.GetAsync(r.MessageId, CancellationToken.None);
        Assert.Null(d!.Destinations[0].Error);
        return JsonNode.Parse(d.Destinations[0].Response!)!;
    }

    private static JsonNode Resource(JsonNode bundle, string type) =>
        bundle["entry"]!.AsArray().Select(e => e!["resource"]!).Single(r => (string?)r["resourceType"] == type);

    [Fact]
    public async Task Patient_takes_every_identifier_name_gender_birth_date_address_and_phone()
    {
        var p = await Convert(Adt, "fhirPatient(msg)");

        Assert.Equal("Patient", (string?)p["resourceType"]);
        var ids = p["identifier"]!.AsArray();
        Assert.Equal(2, ids.Count);
        Assert.Equal("MRN100001", (string?)ids[0]!["value"]);
        Assert.Equal("urn:switchboard:id:NORTH:MR", (string?)ids[0]!["system"]);
        Assert.Equal("NI", (string?)ids[1]!["type"]!["coding"]![0]!["code"]);
        Assert.Equal("Kaya", (string?)p["name"]![0]!["family"]);
        Assert.Equal(["Elif", "Nur"], p["name"]![0]!["given"]!.AsArray().Select(g => (string?)g));
        Assert.Null(p["name"]![0]!["prefix"]);
        Assert.Equal("female", (string?)p["gender"]);
        Assert.Equal("1985-03-12", (string?)p["birthDate"]);
        Assert.Equal("Izmir", (string?)p["address"]![0]!["city"]);
        Assert.Equal("5551234567", (string?)p["telecom"]![0]!["value"]);
    }

    [Fact]
    public async Task Adt_bundle_links_the_encounter_to_the_patient_and_uses_conditional_updates()
    {
        var b = await Convert(Adt, "fhirAdtBundle(msg)");

        Assert.Equal("transaction", (string?)b["type"]);
        var entries = b["entry"]!.AsArray();
        Assert.Equal(2, entries.Count);
        var patientUrl = (string?)entries[0]!["fullUrl"];
        Assert.StartsWith("urn:uuid:", patientUrl);
        Assert.Equal("PUT", (string?)entries[0]!["request"]!["method"]);
        Assert.Equal("Patient?identifier=urn%3Aswitchboard%3Aid%3ANORTH%3AMR%7CMRN100001", (string?)entries[0]!["request"]!["url"]);

        var e = Resource(b, "Encounter");
        Assert.Equal(patientUrl, (string?)e["subject"]!["reference"]);
        Assert.Equal("in-progress", (string?)e["status"]);
        Assert.Equal("IMP", (string?)e["class"]!["code"]);
        Assert.Equal("V7788", (string?)e["identifier"]![0]!["value"]);
        Assert.Equal("ICU / 04 / B", (string?)e["location"]![0]!["location"]!["display"]);
        Assert.Equal("2027-01-01T11:30:00", (string?)e["period"]!["start"]);
    }

    [Theory]
    [InlineData("A03", "finished")]
    [InlineData("A11", "entered-in-error")]
    [InlineData("A05", "planned")]
    public async Task Encounter_status_follows_the_trigger_event(string trigger, string status)
    {
        var b = await Convert(Adt.Replace("ADT^A01", $"ADT^{trigger}", StringComparison.Ordinal), "fhirAdtBundle(msg)");
        Assert.Equal(status, (string?)Resource(b, "Encounter")["status"]);
    }

    [Fact]
    public async Task Oru_bundle_has_an_observation_per_obx_and_a_report_that_lists_them()
    {
        var b = await Convert(Oru, "fhirOruBundle(msg)");

        var observations = b["entry"]!.AsArray().Where(x => (string?)x!["resource"]!["resourceType"] == "Observation").ToList();
        Assert.Equal(3, observations.Count);

        var hb = observations[0]!["resource"]!;
        Assert.Equal("http://loinc.org", (string?)hb["code"]!["coding"]![0]!["system"]);
        Assert.Equal("718-7", (string?)hb["code"]!["coding"]![0]!["code"]);
        Assert.Equal(13.2, (double)hb["valueQuantity"]!["value"]!);
        Assert.Equal("g/dL", (string?)hb["valueQuantity"]!["code"]);
        Assert.Equal(12, (double)hb["referenceRange"]![0]!["low"]!["value"]!);
        Assert.Equal(16, (double)hb["referenceRange"]![0]!["high"]!["value"]!);
        Assert.Equal("final", (string?)hb["status"]);
        Assert.Equal("2027-01-01T10:00:00", (string?)hb["effectiveDateTime"]);

        var platelets = observations[1]!["resource"]!;
        Assert.Equal("LL", (string?)platelets["interpretation"]![0]!["coding"]![0]!["code"]);

        var comment = observations[2]!["resource"]!;
        Assert.Equal("Sample slightly haemolysed", (string?)comment["valueString"]);
        Assert.Equal("preliminary", (string?)comment["status"]);
        Assert.Null(comment["valueQuantity"]);

        var report = Resource(b, "DiagnosticReport");
        Assert.Equal("CBC", (string?)report["code"]!["coding"]![0]!["code"]);
        Assert.Equal("FIL9", (string?)report["identifier"]![0]!["value"]);
        Assert.Equal("ORD1", (string?)report["basedOn"]![0]!["identifier"]!["value"]);
        Assert.Equal(observations.Select(o => (string?)o!["fullUrl"]), report["result"]!.AsArray().Select(r => (string?)r!["reference"]));
        Assert.Equal((string?)b["entry"]![0]!["fullUrl"], (string?)report["subject"]!["reference"]);
    }

    [Fact]
    public async Task Empty_fields_are_left_out_instead_of_sent_as_empty_strings()
    {
        var p = await Convert("MSH|^~\\&|HIS|NORTH|EMR|NORTH|20270101120000||ADT^A08|A2|P|2.5\rPID|1||MRN2^^^NORTH^MR||Doe\r", "fhirPatient(msg)");

        Assert.Null(p["address"]);
        Assert.Null(p["telecom"]);
        Assert.Null(p["birthDate"]);
        Assert.Null(p["name"]![0]!["given"]);
        Assert.DoesNotContain("\"\"", p.ToJsonString(), StringComparison.Ordinal);
    }
}
