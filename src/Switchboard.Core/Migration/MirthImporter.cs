using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Switchboard.Migration;

/// <summary>
/// Converts Mirth Connect channel exports into Switchboard channel definitions. Accepts a single channel export
/// (<c>&lt;channel&gt;</c>), a channel group export, or a full server configuration export; every channel with a source
/// connector is converted. Each result carries findings that say what could not be converted and what the operator
/// has to do about it. Nothing is saved: callers decide what to keep.
/// </summary>
public static partial class MirthImporter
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

        var findings = ExportFindings(doc);
        var configuration = ConfigurationOf(doc, findings);
        var globalScripts = GlobalScriptsOf(doc, findings);
        var configKeys = configuration.Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        var converted = channels.Select((c, i) => new MirthChannelConverter(c, ids[i], idsByMirthId, configKeys).Convert()).ToList();
        converted = WithDependencies(doc, converted, idsByMirthId);
        return new MirthImportResult { Channels = converted, Findings = findings, Configuration = configuration, GlobalScripts = globalScripts };
    }

    /// <summary>A server export lists channel dependencies as pairs of Mirth ids. A dependency on a channel that is not
    /// in the export cannot be mapped to a Switchboard id, so it becomes a finding instead.</summary>
    private static List<ImportedChannel> WithDependencies(XDocument doc, List<ImportedChannel> channels, Dictionary<string, string> idsByMirthId)
    {
        var pairs = doc.Root?.Element("channelDependencies")?.Elements("channelDependency")
            .Select(d => (Dependent: ((string?)d.Element("dependentId"))?.Trim(), Dependency: ((string?)d.Element("dependencyId"))?.Trim()))
            .Where(p => !string.IsNullOrEmpty(p.Dependent) && !string.IsNullOrEmpty(p.Dependency))
            .ToList() ?? [];
        if (pairs.Count == 0) return channels;
        return channels.Select(channel =>
        {
            var mine = pairs.Where(p => string.Equals(p.Dependent, channel.MirthId, StringComparison.OrdinalIgnoreCase)).ToList();
            if (mine.Count == 0 || channel.Definition is null) return channel;
            var mapped = mine.Select(p => idsByMirthId.GetValueOrDefault(p.Dependency!)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            var missing = mine.Where(p => !idsByMirthId.ContainsKey(p.Dependency!)).Select(p => p.Dependency!).ToList();
            var findings = channel.Findings.ToList();
            if (missing.Count > 0)
                findings.Add(new(FindingLevel.Manual, "channel", $"Mirth started this channel after {string.Join(", ", missing)}, which {(missing.Count == 1 ? "is" : "are")} not in this export. Add the Switchboard ids to dependsOn."));
            return channel with { Definition = channel.Definition with { DependsOn = mapped }, Findings = findings };
        }).ToList();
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

    /// <summary>Mirth keeps the configuration map in a server export as entries of a key and a property with a value and
    /// a comment. Values of keys that name a credential are not copied: they become environment variable references.</summary>
    private static List<Scripting.ConfigurationEntry> ConfigurationOf(XDocument doc, List<ImportFinding> findings)
    {
        var entries = new List<Scripting.ConfigurationEntry>();
        var map = doc.Root?.Name.LocalName == "serverConfiguration" ? doc.Root.Element("configurationMap") : null;
        if (map is null) return entries;
        var skipped = new List<string>();
        var secrets = new List<string>();
        foreach (var entry in map.Elements("entry"))
        {
            var key = (string?)entry.Elements().FirstOrDefault()?.Value.Trim() ?? "";
            var property = entry.Elements().Skip(1).FirstOrDefault();
            var value = property is null ? "" : property.HasElements ? (string?)property.Element("value") ?? "" : property.Value;
            var comment = (string?)property?.Element("comment");
            if (Scripting.ConfigurationMap.Validate([new Scripting.ConfigurationEntry { Key = key }]).Count > 0)
            {
                skipped.Add(key);
                continue;
            }
            var converted = new Scripting.ConfigurationEntry { Key = key, Value = value, Description = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim() };
            if (converted.IsSecret && value.Length > 0 && !value.StartsWith("${env:", StringComparison.Ordinal))
            {
                var name = "MIRTH_CFG_" + NonEnv().Replace(key.ToUpperInvariant(), "_").Trim('_');
                secrets.Add(name);
                converted = converted with { Value = "${env:" + name + "}", Secret = true };
            }
            entries.Add(converted);
        }
        if (entries.Count > 0)
            findings.Add(new(FindingLevel.Info, "configuration map",
                $"{entries.Count} configuration map entr{(entries.Count == 1 ? "y was" : "ies were")} converted for configuration.json. Scripts read them with $cfg(key) or configurationMap.get(key) as before; connector settings that used ${{key}} now say ${{cfg:key}}."));
        if (secrets.Count > 0)
            findings.Add(new(FindingLevel.Warning, "configuration map",
                $"Values that look like credentials were not copied. Set these environment variables on the Switchboard server: {string.Join(", ", secrets)}."));
        if (skipped.Count > 0)
            findings.Add(new(FindingLevel.Manual, "configuration map",
                $"These keys cannot be used as they are (letters, digits, dots, dashes, underscores and colons only): {string.Join(", ", skipped.Select(k => $"'{k}'"))}. Add them to configuration.json under a new name."));
        return entries;
    }

    /// <summary>Mirth's global scripts, keyed Deploy, Undeploy, Preprocessor and Postprocessor. The ones Mirth fills with
    /// comments and a bare return are left out.</summary>
    private static Scripting.GlobalScriptSet? GlobalScriptsOf(XDocument doc, List<ImportFinding> findings)
    {
        var scripts = doc.Root?.Name.LocalName == "serverConfiguration" ? doc.Root.Element("globalScripts") : null;
        if (scripts is null) return null;
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in scripts.Elements("entry"))
        {
            var parts = entry.Elements().ToList();
            if (parts.Count < 2) continue;
            var name = parts[0].Value.Trim().ToLowerInvariant();
            var code = parts[1].Value;
            if (!Scripting.GlobalScriptSet.Names.Contains(name) || MirthChannelConverter.IsNoOp(code)) continue;
            var result = E4xRewriter.Rewrite(code);
            var element = $"global {name} script";
            if (result.Rewrites > 0)
                findings.Add(new(FindingLevel.Info, element, $"{result.Rewrites} E4X expression{(result.Rewrites == 1 ? " was" : "s were")} rewritten to Switchboard's API. Review the script."));
            if (result.E4xLines.Count > 0)
                findings.Add(new(FindingLevel.Manual, element, $"Uses E4X, which Switchboard does not support: {string.Join("; ", result.E4xLines.Take(5).Select(l => $"line {l.Line}: {l.Text}"))}."));
            if (result.MirthApis.Count > 0)
                findings.Add(new(FindingLevel.Manual, element, $"Uses {string.Join(", ", result.MirthApis)}, which Switchboard's sandbox does not provide."));
            found[name] = result.Code;
        }
        if (found.Count == 0) return null;
        if (found.ContainsKey("deploy") || found.ContainsKey("undeploy"))
            findings.Add(new(FindingLevel.Info, "global scripts",
                "Mirth ran the global deploy and undeploy scripts once for a whole redeploy. Switchboard runs them each time a channel starts or stops, before its deploy script and after its undeploy script."));
        return new Scripting.GlobalScriptSet
        {
            Deploy = found.GetValueOrDefault("deploy"),
            Undeploy = found.GetValueOrDefault("undeploy"),
            Preprocessor = found.GetValueOrDefault("preprocessor"),
            Postprocessor = found.GetValueOrDefault("postprocessor"),
        };
    }

    [GeneratedRegex("[^A-Z0-9]+")]
    private static partial Regex NonEnv();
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
        return findings;
    }
}
