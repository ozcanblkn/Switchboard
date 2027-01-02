using System.Text.Json;
using Switchboard.Channels;
using Switchboard.Migration;

namespace Switchboard.Server.Migration;

/// <summary><c>Switchboard.Server import-mirth &lt;export.xml&gt; [--out dir] [--disable] [--force]</c>: converts a Mirth export
/// into channel files and prints what still needs a person.</summary>
public static class MirthImportCommand
{
    public const string Usage =
        """
        Usage: Switchboard.Server import-mirth <export.xml> [--out <directory>] [--disable] [--force]

          --out <directory>  where the channel files are written (default: mirth-import)
          --disable          write every channel with enabled: false, so nothing starts before it is reviewed
          --force            replace files that already exist in the directory

        A server export also yields server/configuration.json (the configuration map), server/global/*.js
        (global scripts), server/templates/*.js (code template libraries) and server/alerts.json (alerts),
        laid out as in the config folder.
        """;

    /// <returns>0 on success, 1 when the export cannot be read, 2 for wrong arguments.</returns>
    public static int Run(IReadOnlyList<string> args, TextWriter output, TextWriter error)
    {
        string? file = null;
        var directory = "mirth-import";
        bool disable = false, force = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--out" when i + 1 < args.Count: directory = args[++i]; break;
                case "--disable": disable = true; break;
                case "--force": force = true; break;
                case var a when !a.StartsWith("--", StringComparison.Ordinal) && file is null: file = a; break;
                default:
                    error.WriteLine(Usage);
                    return 2;
            }
        }
        if (file is null)
        {
            error.WriteLine(Usage);
            return 2;
        }

        // Mirth channels often use legacy code pages (windows-1254, iso-8859-9); the validator must know them
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        MirthImportResult result;
        try
        {
            result = MirthImporter.Import(File.ReadAllText(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MirthImportException)
        {
            error.WriteLine($"Could not import {file}: {ex.Message}");
            return 1;
        }

        var definitions = result.Channels.Select(c => c.Definition).OfType<ChannelDefinition>()
            .Select(d => disable ? d with { Enabled = false } : d)
            .ToList();
        Directory.CreateDirectory(directory);
        // validate against what is already in the directory, so a clash with an earlier import shows up now
        var validation = MirthImportReport.Validate(definitions, ExistingChannels(directory, definitions));

        var written = 0;
        var skipped = new List<string>();
        foreach (var definition in definitions)
        {
            var path = Path.Combine(directory, definition.Id + ".json");
            if (File.Exists(path) && !force)
            {
                skipped.Add(definition.Id);
                continue;
            }
            File.WriteAllText(path, ChannelJson.Serialize(definition));
            written++;
        }

        // server settings go in a folder of their own, laid out as in the config folder, so a *.json glob over the
        // output still finds only channels
        var settings = new List<(string File, string Text)>();
        if (result.Configuration.Count > 0) settings.Add(("configuration.json", Scripting.ConfigurationMap.Serialize(result.Configuration)));
        foreach (var name in Scripting.GlobalScriptSet.Names)
            if (result.GlobalScripts?.Get(name) is { } code) settings.Add((Path.Combine("global", name + ".js"), code));
        foreach (var template in result.Templates) settings.Add((Path.Combine("templates", template.Name + ".js"), template.Code));
        if (result.Alerts.Count > 0) settings.Add(("alerts.json", Switchboard.Alerts.AlertJson.Serialize(new Switchboard.Alerts.AlertFile { Alerts = result.Alerts })));
        var writtenSettings = new List<string>();
        foreach (var (name, text) in settings)
        {
            var path = Path.Combine(directory, "server", name);
            if (File.Exists(path) && !force)
            {
                skipped.Add("server/" + name.Replace(Path.DirectorySeparatorChar, '/'));
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            writtenSettings.Add("server/" + name.Replace(Path.DirectorySeparatorChar, '/'));
        }

        output.Write(MirthImportReport.Format(result, validation));
        output.WriteLine($"Wrote {written} channel file{(written == 1 ? "" : "s")} to {Path.GetFullPath(directory)}.");
        if (writtenSettings.Count > 0)
            output.WriteLine($"Wrote {string.Join(", ", writtenSettings)}; copy {(writtenSettings.Count == 1 ? "it" : "them")} into the config folder next to channels/.");
        if (skipped.Count > 0)
            output.WriteLine($"Skipped {string.Join(", ", skipped)}: the file already exists. Run again with --force to replace it.");
        return 0;
    }

    private static List<ChannelDefinition> ExistingChannels(string directory, List<ChannelDefinition> incoming)
    {
        var existing = new List<ChannelDefinition>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            if (incoming.Any(c => c.Id == Path.GetFileNameWithoutExtension(path))) continue;
            try
            {
                existing.Add(ChannelJson.Deserialize(File.ReadAllText(path)));
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException)
            {
                // not a channel file, or a broken one: it cannot clash with anything
            }
        }
        return existing;
    }
}
