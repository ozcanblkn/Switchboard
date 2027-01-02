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
        WebSource s => new HttpSourceConnector(channel.Id, s, httpSources),
        FileSource s => new FileSourceConnector(s, loggers.CreateLogger<FileSourceConnector>()),
        ScriptSource s => new ScriptSourceConnector(s, channel, scripts, maps, loggers.CreateLogger<ScriptSourceConnector>()),
        DatabaseSource s => new DatabaseSourceConnector(s, loggers.CreateLogger<DatabaseSourceConnector>()),
        SftpSource s => new SftpSourceConnector(s, loggers.CreateLogger<SftpSourceConnector>()),
        FtpSource s => new FtpSourceConnector(s, loggers.CreateLogger<FtpSourceConnector>()),
        S3Source s => new S3SourceConnector(s, http, loggers.CreateLogger<S3SourceConnector>()),
        DicomSource s => new DicomSourceConnector(s, loggers.CreateLogger<DicomSourceConnector>()),
        ChannelSource => throw new InvalidOperationException("Channel sources are fed by the router and have no connector."),
        _ => throw new NotSupportedException($"Source type {channel.Source.GetType().Name} is not supported."),
    };

    public IDestinationConnector CreateDestination(DestinationDefinition destination) => destination switch
    {
        MllpDestination d => new MllpDestinationConnector(d, loggers.CreateLogger<MllpDestinationConnector>()),
        HttpDestination d => new HttpDestinationConnector(d, http),
        SoapDestination d => new SoapDestinationConnector(d, http),
        FileDestination d => new FileDestinationConnector(d),
        ChannelDestination d => new ChannelDestinationConnector(d, router),
        ScriptDestination d => new ScriptDestinationConnector(d, scripts),
        DatabaseDestination d => new DatabaseDestinationConnector(d),
        SftpDestination d => new SftpDestinationConnector(d),
        FtpDestination d => new FtpDestinationConnector(d),
        S3Destination d => new S3DestinationConnector(d, http),
        SmtpDestination d => new SmtpDestinationConnector(d),
        DicomDestination d => new DicomDestinationConnector(d),
        DocumentDestination d => new DocumentDestinationConnector(d),
        _ => throw new NotSupportedException($"Destination type {destination.GetType().Name} is not supported."),
    };

    public string DescribeSource(SourceDefinition source) => source switch
    {
        MllpSource s => $"{MllpSourceConnector.Protocol(s.Framing, s.Tls)} {(s.Mode == TcpMode.Client ? "client to " : "")}{s.Host}:{s.Port}",
        WebSource s => HttpSourceConnector.Describe(s),
        FileSource s => $"File {s.Directory.TrimEnd('/', '\\')}/{s.Pattern}",
        ScriptSource s => $"JavaScript every {s.PollSeconds} s",
        ChannelSource => "Channel reader",
        DatabaseSource s => $"Database {Databases.Describe(s.Driver, s.ConnectionString)} every {s.PollSeconds} s",
        SftpSource s => Sftp.Describe(s.Connection, s.Directory) + "/" + s.Pattern,
        FtpSource s => Ftp.Describe(s.Connection, s.Directory) + "/" + s.Pattern,
        S3Source s => S3Client.Describe(s.Connection, S3Client.Folder(s.Prefix) + s.Pattern),
        DicomSource s => DicomSourceConnector.Describe(s),
        _ => source.GetType().Name,
    };

    public static string DescribeDestination(DestinationDefinition destination) => destination switch
    {
        MllpDestination d => $"{MllpSourceConnector.Protocol(d.Framing, d.Tls)} {d.Host}:{d.Port}",
        // shown to every console user, viewers included: a password in the URL must not leak through the status
        HttpDestination d => $"HTTP {d.Method} {SecretRedactor.RedactUrl(d.Url)}",
        SoapDestination d => $"SOAP {SecretRedactor.RedactUrl(d.Url)}",
        FileDestination d => $"File {d.Directory.TrimEnd('/', '\\')}/{d.FileName}",
        ChannelDestination d => $"Channel {d.ChannelId}",
        ScriptDestination => "JavaScript",
        DatabaseDestination d => $"Database {Databases.Describe(d.Driver, d.ConnectionString)}",
        SftpDestination d => Sftp.Describe(d.Connection, d.Directory) + "/" + d.FileName,
        FtpDestination d => Ftp.Describe(d.Connection, d.Directory) + "/" + d.FileName,
        S3Destination d => S3Client.Describe(d.Connection, S3Client.Folder(d.Prefix) + d.FileName),
        SmtpDestination d => $"E-mail to {d.To}",
        DicomDestination d => DicomDestinationConnector.Describe(d),
        DocumentDestination d => DocumentDestinationConnector.Describe(d),
        _ => destination.GetType().Name,
    };
}
