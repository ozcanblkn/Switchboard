using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Switchboard.Migration;

/// <summary>
/// Converts Mirth Connect channel exports into Switchboard channel definitions. Accepts a single channel export
/// (<c>&lt;channel&gt;</c>), a channel group export, or a full server configuration export; every channel with a source
/// connector is converted. Each result carries findings that say what could not be converted and what the operator
/// has to do about it. Nothing is saved: callers decide what to keep.
/// </summary>
public static class MirthImporter
{
    public static MirthImportResult Import(string xml)
    {
        XDocument doc;
        try
        {
            // exports come from other machines: no DTDs, no external entities
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            doc = XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new MirthImportException($"The file is not valid XML: {ex.Message}", ex);
        }
        return Import(doc);
    }

    public static MirthImportResult Import(XDocument doc)
    {
        // a server export lists each channel once under <channels>; group membership is stored as bare id references
        var channels = doc.Descendants("channel")
            .Where(c => c.Element("sourceConnector") is not null)
            .DistinctBy(c => (string?)c.Element("id") ?? Guid.NewGuid().ToString(), StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (channels.Count == 0)
            throw new MirthImportException("The file holds no Mirth channel. Export a channel, a channel group or the server configuration from the Mirth Administrator and try again.");

        var used = new HashSet<string>(StringComparer.Ordinal);
        var ids = channels.Select(c => UniqueId(Slug((string?)c.Element("name") ?? ""), used)).ToList();
        var idsByMirthId = channels.Select((c, i) => ((string?)c.Element("id"), ids[i]))
            .Where(p => p.Item1 is not null)
            .ToDictionary(p => p.Item1!, p => p.Item2, StringComparer.OrdinalIgnoreCase);

        var converted = channels.Select((c, i) => new MirthChannelConverter(c, ids[i], idsByMirthId).Convert()).ToList();
        return new MirthImportResult { Channels = converted, Findings = ExportFindings(doc) };
    }

    /// <summary>A channel id from a Mirth channel name: lower-case letters, digits and dashes, at most 64 characters.</summary>
    public static string Slug(string name)
    {
        var decomposed = name.Replace('ı', 'i').Replace('İ', 'i').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            var c = char.ToLowerInvariant(ch);
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var slug = sb.ToString().Trim('-');
        if (slug.Length > 60) slug = slug[..60].TrimEnd('-');
        return slug.Length == 0 ? "channel" : slug;
    }

    private static string UniqueId(string slug, HashSet<string> used)
    {
        var id = slug;
        for (var n = 2; !used.Add(id); n++) id = $"{slug}-{n}";
        return id;
    }

    private static List<ImportFinding> ExportFindings(XDocument doc)
    {
        var findings = new List<ImportFinding>();
        var templates = doc.Descendants("codeTemplate").Count(t => t.Element("name") is not null);
        if (templates > 0)
            findings.Add(new(FindingLevel.Manual, "code templates",
                $"{templates} code template{(templates == 1 ? " was" : "s were")} not converted. Copy the functions your channels call into templates/*.js and rewrite any E4X in them."));
        var alerts = doc.Descendants("alertModel").Count();
        if (alerts > 0)
            findings.Add(new(FindingLevel.Manual, "alerts",
                $"{alerts} alert{(alerts == 1 ? " was" : "s were")} not converted. Write the rules you still need in alerts.json."));
        if (doc.Root?.Name.LocalName == "serverConfiguration" && doc.Root.Element("configurationMap")?.HasElements == true)
            findings.Add(new(FindingLevel.Warning, "configuration map",
                "The configuration map was not converted. Values channels read with $cfg() or ${...} have to be supplied as environment variables (${env:NAME})."));
        return findings;
    }
}
