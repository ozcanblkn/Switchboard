using Switchboard.Channels;

namespace Switchboard.Migration;

/// <summary>How much attention a finding needs.</summary>
public enum FindingLevel
{
    /// <summary>Converted, but the behaviour differs slightly; worth reading once.</summary>
    Info,
    /// <summary>Converted with a guess or a default; check the value before going live.</summary>
    Warning,
    /// <summary>Not converted, or converted into something that will not work as is; the operator has to finish it.</summary>
    Manual,
}

/// <summary>One thing the operator should know about a converted channel: which element, and what to do.</summary>
public sealed record ImportFinding(FindingLevel Level, string Element, string Message);

/// <summary>The result for one channel of the export. <see cref="Definition"/> is null when the channel cannot run
/// on Switchboard at all (for example a source connector type it does not have).</summary>
public sealed record ImportedChannel
{
    public required string MirthId { get; init; }
    public required string Name { get; init; }
    /// <summary>The Switchboard id, derived from the name and unique within the export.</summary>
    public required string Id { get; init; }
    public ChannelDefinition? Definition { get; init; }
    public IReadOnlyList<ImportFinding> Findings { get; init; } = [];
}

public sealed record MirthImportResult
{
    public IReadOnlyList<ImportedChannel> Channels { get; init; } = [];
    /// <summary>Findings about the export as a whole, such as code template libraries that were not converted.</summary>
    public IReadOnlyList<ImportFinding> Findings { get; init; } = [];

    /// <summary>The server configuration map of a server export, for <c>configuration.json</c>; empty otherwise.</summary>
    public IReadOnlyList<Scripting.ConfigurationEntry> Configuration { get; init; } = [];

    /// <summary>The global scripts of a server export that do something, for <c>global/*.js</c>; null otherwise.</summary>
    public Scripting.GlobalScriptSet? GlobalScripts { get; init; }

    /// <summary>Code template libraries, one file each for <c>templates/</c>.</summary>
    public IReadOnlyList<ImportedTemplate> Templates { get; init; } = [];

    /// <summary>Alerts converted to rules for <c>alerts.json</c>.</summary>
    public IReadOnlyList<Alerts.AlertRule> Alerts { get; init; } = [];
}

/// <summary>A file for <c>templates/</c>: <see cref="Name"/> is a valid template name, without the extension.</summary>
public sealed record ImportedTemplate(string Name, string Code);

/// <summary>The file is not XML, or holds no channel.</summary>
public sealed class MirthImportException(string message, Exception? inner = null) : Exception(message, inner);
