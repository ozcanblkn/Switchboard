using System.Text;
using Switchboard.Channels;

namespace Switchboard.Migration;

/// <summary>Validation and a plain-text report for an import, shared by the command line and the API.</summary>
public static class MirthImportReport
{
    /// <summary>Runs the channel validator on every converted channel, as if all of them were saved next to
    /// <paramref name="existing"/> (channels with the same id are replaced). Returns the errors per channel id.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Validate(IEnumerable<ChannelDefinition> imported, IEnumerable<ChannelDefinition> existing,
        IReadOnlyCollection<int>? reservedPorts = null)
    {
        var incoming = imported.ToList();
        var merged = existing.Where(e => incoming.All(c => c.Id != e.Id)).Concat(incoming).ToList();
        return incoming.ToDictionary(c => c.Id, c => ChannelValidator.Validate(c, merged, reservedPorts), StringComparer.Ordinal);
    }

    public static string Format(MirthImportResult result, IReadOnlyDictionary<string, IReadOnlyList<string>> validation)
    {
        var sb = new StringBuilder();
        foreach (var channel in result.Channels)
        {
            sb.Append(channel.Name).Append(channel.Definition is null ? "  (not converted)" : $"  ->  {channel.Id}.json").AppendLine();
            foreach (var f in Sorted(channel.Findings)) Line(sb, f);
            foreach (var error in validation.GetValueOrDefault(channel.Id) ?? [])
                sb.Append("  invalid  ").Append(error).AppendLine();
            if (channel.Findings.Count == 0 && channel.Definition is not null && validation.GetValueOrDefault(channel.Id) is null or { Count: 0 })
                sb.AppendLine("  converted without findings");
            sb.AppendLine();
        }
        if (result.Findings.Count > 0)
        {
            sb.AppendLine("Export");
            foreach (var f in Sorted(result.Findings)) Line(sb, f);
            sb.AppendLine();
        }

        var all = result.Channels.SelectMany(c => c.Findings).Concat(result.Findings).ToList();
        var converted = result.Channels.Count(c => c.Definition is not null);
        var invalid = validation.Count(v => v.Value.Count > 0);
        sb.Append($"{converted} of {result.Channels.Count} channel{(result.Channels.Count == 1 ? "" : "s")} converted")
            .Append($", {Count(all, FindingLevel.Manual)} manual, {Count(all, FindingLevel.Warning)} warning{(Count(all, FindingLevel.Warning) == 1 ? "" : "s")}, {Count(all, FindingLevel.Info)} info")
            .Append(invalid > 0 ? $"; {invalid} channel{(invalid == 1 ? " does" : "s do")} not pass validation yet." : ".")
            .AppendLine();
        return sb.ToString();
    }

    private static IEnumerable<ImportFinding> Sorted(IEnumerable<ImportFinding> findings) => findings.OrderByDescending(f => f.Level);

    private static int Count(IEnumerable<ImportFinding> findings, FindingLevel level) => findings.Count(f => f.Level == level);

    private static void Line(StringBuilder sb, ImportFinding f) =>
        sb.Append("  ").Append(f.Level.ToString().ToLowerInvariant().PadRight(8)).Append(' ').Append(f.Element).Append(": ").Append(f.Message).AppendLine();
}
