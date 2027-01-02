using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Switchboard.Alerts;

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

        var findings = new List<ImportFinding>();
        var configuration = ConfigurationOf(doc, findings);
        var globalScripts = GlobalScriptsOf(doc, findings);
        var configKeys = configuration.Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        var converted = channels.Select((c, i) => new MirthChannelConverter(c, ids[i], idsByMirthId, configKeys).Convert()).ToList();
        converted = WithDependencies(doc, converted, idsByMirthId);
        converted = WithGroups(doc, converted);
        var templates = TemplatesOf(doc, findings);
        var alerts = AlertsOf(doc, idsByMirthId, findings);
        return new MirthImportResult { Channels = converted, Findings = findings, Configuration = configuration, GlobalScripts = globalScripts, Templates = templates, Alerts = alerts };
    }

    /// <summary>
    /// Channel groups become the <c>group</c> field, the console's folders. A group export holds its channels whole and a
    /// server export lists members by id; both carry the ids under <c>channelGroup/channels/channel/id</c>. Mirth's
    /// default group is where ungrouped channels live, so it maps to no group.
    /// </summary>
    private static List<ImportedChannel> WithGroups(XDocument doc, List<ImportedChannel> channels)
    {
        var groupByMirthId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in doc.Descendants("channelGroup"))
        {
            var name = ((string?)group.Element("name"))?.Trim();
            var id = ((string?)group.Element("id"))?.Trim();
            if (string.IsNullOrEmpty(name) || id == "Default Group" || name == "[Default Group]") continue;
            // the channel definition allows 64 characters without control characters
            name = new string([.. name.Where(ch => !char.IsControl(ch))]);
            if (name.Length > 64) name = name[..64].TrimEnd();
            foreach (var member in group.Element("channels")?.Elements("channel") ?? [])
                if (((string?)member.Element("id"))?.Trim() is { Length: > 0 } channelId) groupByMirthId.TryAdd(channelId, name);
        }
        if (groupByMirthId.Count == 0) return channels;
        return [.. channels.Select(c => c.Definition is not null && groupByMirthId.TryGetValue(c.MirthId, out var g)
            ? c with { Definition = c.Definition with { Group = g } }
            : c)];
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

    /// <summary>
    /// Code template libraries become one file each in <c>templates/</c>, named after the library. Function and
    /// compiled-code templates are kept, with the same E4X rewriting as channel scripts; drawer snippets are only an
    /// editor aid in Mirth and are left out. Switchboard loads every template into every script, so Mirth's context
    /// restrictions no longer apply.
    /// </summary>
    private static List<ImportedTemplate> TemplatesOf(XDocument doc, List<ImportFinding> findings)
    {
        var templates = new List<ImportedTemplate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var drawer = 0;
        var libraries = doc.Descendants("codeTemplateLibrary")
            .Select(l => (Name: (string?)l.Element("name") ?? "code templates", Templates: l.Element("codeTemplates")?.Elements("codeTemplate").ToList() ?? []))
            .ToList();
        // exports from before libraries existed (Mirth 3.2 and older) list the templates on their own
        var loose = doc.Descendants("codeTemplate").Where(t => !t.Ancestors("codeTemplateLibrary").Any()).ToList();
        if (loose.Count > 0) libraries.Add(("code templates", loose));

        foreach (var (libraryName, members) in libraries)
        {
            var parts = new List<string>();
            var rewrites = 0;
            var e4x = new List<string>();
            var apis = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var template in members)
            {
                var id = (string?)template.Element("id") ?? Guid.NewGuid().ToString();
                if (!seen.Add(id)) continue;
                var name = (string?)template.Element("name") ?? "template";
                var properties = template.Element("properties");
                var type = ((string?)properties?.Element("type") ?? (string?)template.Element("type") ?? "FUNCTION").Trim().ToUpperInvariant();
                var code = (string?)properties?.Element("code") ?? (string?)template.Element("code") ?? "";
                if (type is "DRAWER_CODE" or "CODE")
                {
                    drawer++;
                    continue;
                }
                if (code.Trim().Length == 0) continue;
                var result = E4xRewriter.Rewrite(code);
                rewrites += result.Rewrites;
                e4x.AddRange(result.E4xLines.Select(l => $"{name} line {l.Line}: {l.Text}"));
                foreach (var api in result.MirthApis) apis.Add(api);
                parts.Add($"// {name}\n{result.Code.TrimEnd()}\n");
            }
            if (parts.Count == 0) continue;
            var file = UniqueId(Slug(libraryName), used);
            var text = $"// Converted from the Mirth code template library \"{libraryName}\".\n\n" + string.Join("\n", parts);
            templates.Add(new ImportedTemplate(file, text));
            var element = $"code template library '{libraryName}'";
            findings.Add(new(FindingLevel.Info, element, $"{parts.Count} template{(parts.Count == 1 ? "" : "s")} went to templates/{file}.js. Every Switchboard script can call them, whatever contexts Mirth allowed."));
            if (rewrites > 0)
                findings.Add(new(FindingLevel.Info, element, $"{rewrites} E4X expression{(rewrites == 1 ? " was" : "s were")} rewritten to Switchboard's API. Review the functions."));
            if (e4x.Count > 0)
                findings.Add(new(FindingLevel.Manual, element, $"Uses E4X, which Switchboard does not support: {string.Join("; ", e4x.Take(5))}{(e4x.Count > 5 ? $" and {e4x.Count - 5} more" : "")}."));
            if (apis.Count > 0)
                findings.Add(new(FindingLevel.Manual, element, $"Uses {string.Join(", ", apis)}, which Switchboard's sandbox does not provide."));
            if (Scripting.ScriptHost.Validate(text) is { } error && !error.Contains("Illegal return", StringComparison.Ordinal))
                findings.Add(new(FindingLevel.Manual, element, $"templates/{file}.js does not parse yet ({error}); fix it before saving."));
        }
        if (drawer > 0)
            findings.Add(new(FindingLevel.Info, "code templates", $"{drawer} code snippet{(drawer == 1 ? " was" : "s were")} left out: Mirth only offered them in the editor, and they never ran on their own."));
        return templates;
    }

    /// <summary>
    /// Mirth error alerts become <c>error</c> rules. Channels are mapped to the converted ids, e-mail recipients and
    /// channel actions are kept; what Switchboard has no equivalent for (the error type filter, the regular expression,
    /// custom subjects and templates, alerts to Mirth users) is reported.
    /// </summary>
    private static List<AlertRule> AlertsOf(XDocument doc, IReadOnlyDictionary<string, string> idsByMirthId, List<ImportFinding> findings)
    {
        var rules = new List<AlertRule>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var alert in doc.Descendants("alertModel"))
        {
            var name = ((string?)alert.Element("name"))?.Trim() is { Length: > 0 } n ? n : "alert";
            var element = $"alert '{name}'";
            var trigger = alert.Element("trigger");
            if (trigger is null || trigger.Element("errorEventTypes") is null && trigger.Element("alertChannels") is null)
            {
                findings.Add(new(FindingLevel.Manual, element, $"The alert uses a trigger Switchboard cannot read ({trigger?.Attribute("class")?.Value ?? "none"}). Write the rule in alerts.json."));
                continue;
            }
            var types = trigger.Element("errorEventTypes")?.Elements().Select(e => e.Value.Trim()).Where(v => v.Length > 0).ToList() ?? [];
            if (types.Count > 0 && !types.Contains("ANY", StringComparer.OrdinalIgnoreCase))
                findings.Add(new(FindingLevel.Warning, element, $"Mirth alerted on {string.Join(", ", types)} errors only. Switchboard's error rule fires on every failed message of the channels it covers."));
            if (((string?)trigger.Element("regex"))?.Trim() is { Length: > 0 } regex)
                findings.Add(new(FindingLevel.Warning, element, $"Mirth only alerted when the error matched /{regex}/. Switchboard has no such filter; the rule fires on every error."));

            var channels = new List<string>();
            var scope = trigger.Element("alertChannels");
            IEnumerable<string> Ids(string list) => scope?.Element(list)?.Elements().Select(e => e.Value.Trim()) ?? [];
            var missing = new List<string>();
            if (string.Equals((string?)scope?.Element("newChannelSource"), "true", StringComparison.OrdinalIgnoreCase) || string.Equals((string?)scope?.Element("newChannelDestination"), "true", StringComparison.OrdinalIgnoreCase))
            {
                // every channel, new ones included, except those switched off
                var excluded = Ids("disabledChannels").ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (excluded.Count > 0) channels.AddRange(idsByMirthId.Where(p => !excluded.Contains(p.Key)).Select(p => p.Value));
                if (excluded.Count > 0)
                    findings.Add(new(FindingLevel.Info, element, "Mirth applied the alert to every channel but a few, new channels included. Switchboard lists the channels of this export; add channels created later to the rule."));
            }
            else
            {
                foreach (var mirthId in Ids("enabledChannels").Concat(scope?.Element("partialChannels")?.Elements("entry").Select(e => e.Elements().FirstOrDefault()?.Value.Trim() ?? "") ?? []))
                {
                    if (mirthId.Length == 0) continue;
                    if (idsByMirthId.TryGetValue(mirthId, out var id)) channels.Add(id);
                    else missing.Add(mirthId);
                }
                if (scope?.Element("partialChannels")?.HasElements == true)
                    findings.Add(new(FindingLevel.Info, element, "Mirth alerted on some connectors of a channel only. Switchboard's rule covers the whole channel."));
                if (missing.Count > 0)
                    findings.Add(new(FindingLevel.Manual, element, $"The alert covered channels that are not in this export ({string.Join(", ", missing)}). Add their Switchboard ids to the rule."));
                if (channels.Count == 0)
                {
                    findings.Add(new(FindingLevel.Manual, element, "None of the alert's channels are in this export, so it was not converted."));
                    continue;
                }
            }

            var actions = new List<AlertAction>();
            foreach (var group in alert.Descendants("alertActionGroup"))
            {
                foreach (var action in group.Descendants("alertAction"))
                {
                    var protocol = ((string?)action.Element("protocol"))?.Trim() ?? "";
                    var recipient = ((string?)action.Element("recipient"))?.Trim() ?? "";
                    switch (protocol.ToUpperInvariant())
                    {
                        case "EMAIL" when recipient.Length > 0:
                            actions.Add(new EmailAction(recipient));
                            break;
                        case "CHANNEL" when idsByMirthId.TryGetValue(recipient, out var target):
                            actions.Add(new ChannelAction(target));
                            break;
                        case "CHANNEL":
                            findings.Add(new(FindingLevel.Manual, element, $"The alert sent to channel {recipient}, which is not in this export. Add a channel action for the Switchboard channel that should receive it."));
                            break;
                        case "USER":
                            findings.Add(new(FindingLevel.Manual, element, $"The alert went to the Mirth user {recipient}. Switchboard sends alerts to e-mail addresses; add one for that person."));
                            break;
                        default:
                            findings.Add(new(FindingLevel.Manual, element, $"The alert action '{protocol}' has no Switchboard equivalent."));
                            break;
                    }
                }
                if (((string?)group.Element("subject"))?.Trim() is { Length: > 0 } || ((string?)group.Element("template"))?.Trim() is { Length: > 0 })
                    findings.Add(new(FindingLevel.Info, element, "Mirth used a custom subject or message template. Switchboard writes its own text: the channel, the error and a link to the message."));
            }
            if (actions.Count == 0)
            {
                findings.Add(new(FindingLevel.Manual, element, "The alert has no action Switchboard can carry out, so it was not converted. Add it to alerts.json with an e-mail, webhook or channel action."));
                continue;
            }
            rules.Add(new AlertRule
            {
                Id = UniqueId(Slug(name), used),
                Name = name,
                Enabled = !string.Equals((string?)alert.Element("enabled"), "false", StringComparison.OrdinalIgnoreCase),
                Condition = AlertCondition.Error,
                Channels = channels.Distinct(StringComparer.Ordinal).ToList(),
                Actions = actions,
            });
        }
        if (rules.Count > 0)
            findings.Add(new(FindingLevel.Info, "alerts", $"{rules.Count} alert{(rules.Count == 1 ? " was" : "s were")} converted to error rules for alerts.json. E-mail actions need Switchboard:Smtp in the server settings."));
        return rules;
    }

    [GeneratedRegex("[^A-Z0-9]+")]
    private static partial Regex NonEnv();
}
