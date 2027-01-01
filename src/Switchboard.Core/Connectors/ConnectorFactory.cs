using Microsoft.Extensions.Logging;
using Switchboard.Channels;
using Switchboard.Pipeline;
using Switchboard.Scripting;

namespace Switchboard.Connectors;

public sealed class ConnectorFactory(HttpSourceRegistry httpSources, HttpClient http, IChannelRouter router, ScriptHost scripts, ILoggerFactory loggers)
{
    public ISourceConnector CreateSource(ChannelDefinition channel, MessageMaps maps) => channel.Source switch
    {
        MllpSource s => new MllpSourceConnector(s, loggers.CreateLogger<MllpSourceConnector>()),
        HttpSource s => new HttpSourceConnector(channel.Id, s, httpSources),
        FileSource s => new FileSourceConnector(s, loggers.CreateLogger<FileSourceConnector>()),
        ScriptSource s => new ScriptSourceConnector(s, channel, scripts, maps, loggers.CreateLogger<ScriptSourceConnector>()),
        ChannelSource => throw new InvalidOperationException("Channel sources are fed by the router and have no connector."),
        _ => throw new NotSupportedException($"Source type {channel.Source.GetType().Name} is not supported."),
    };

    public IDestinationConnector CreateDestination(DestinationDefinition destination) => destination switch
    {
        MllpDestination d => new MllpDestinationConnector(d, loggers.CreateLogger<MllpDestinationConnector>()),
        HttpDestination d => new HttpDestinationConnector(d, http),
        FileDestination d => new FileDestinationConnector(d),
        ChannelDestination d => new ChannelDestinationConnector(d, router),
        ScriptDestination d => new ScriptDestinationConnector(d, scripts),
        _ => throw new NotSupportedException($"Destination type {destination.GetType().Name} is not supported."),
    };

    public string DescribeSource(SourceDefinition source) => source switch
    {
        MllpSource s => $"MLLP {s.Host}:{s.Port}",
        HttpSource s => $"HTTP /in/{s.Path.Trim('/')}",
        FileSource s => $"File {s.Directory.TrimEnd('/', '\\')}/{s.Pattern}",
        ScriptSource s => $"JavaScript every {s.PollSeconds} s",
        ChannelSource => "Channel reader",
        _ => source.GetType().Name,
    };

    public static string DescribeDestination(DestinationDefinition destination) => destination switch
    {
        MllpDestination d => $"MLLP {d.Host}:{d.Port}",
        HttpDestination d => $"HTTP {d.Method} {d.Url}",
        FileDestination d => $"File {d.Directory.TrimEnd('/', '\\')}/{d.FileName}",
        ChannelDestination d => $"Channel {d.ChannelId}",
        ScriptDestination => "JavaScript",
        _ => destination.GetType().Name,
    };
}
