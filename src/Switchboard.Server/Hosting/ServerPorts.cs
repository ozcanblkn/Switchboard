using System.Globalization;

namespace Switchboard.Server.Hosting;

/// <summary>
/// The ports the main web server will listen on, read from the same settings Kestrel reads: <c>Urls</c> (also set by
/// ASPNETCORE_URLS and --urls), <c>HTTP_PORTS</c> and <c>HTTPS_PORTS</c>, and the <c>Kestrel:Endpoints</c> section.
/// Channel validation keeps listeners off them, so a conflict is reported when the channel is saved rather than as a
/// bind failure at deploy.
/// </summary>
public static class ServerPorts
{
    public static IReadOnlyCollection<int> From(IConfiguration configuration)
    {
        var ports = new HashSet<int>();
        foreach (var url in Split(configuration["urls"])) AddUrl(url, ports);
        foreach (var port in Split(configuration["http_ports"]).Concat(Split(configuration["https_ports"])))
            if (int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var p)) ports.Add(p);
        foreach (var endpoint in configuration.GetSection("Kestrel:Endpoints").GetChildren())
            AddUrl(endpoint["Url"], ports);
        // Kestrel's own default when nothing is configured
        if (ports.Count == 0) ports.Add(5000);
        return ports;
    }

    private static IEnumerable<string> Split(string? list) =>
        (list ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>"http://+:8080", "https://*:8443", "http://[::]:80" or "http://localhost" (port 80).</summary>
    private static void AddUrl(string? url, HashSet<int> ports)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        // + and * are Kestrel's wildcards and not valid host names for Uri
        var normalised = url.Replace("://+", "://wildcard", StringComparison.Ordinal).Replace("://*", "://wildcard", StringComparison.Ordinal);
        if (Uri.TryCreate(normalised, UriKind.Absolute, out var uri) && uri.Port > 0) ports.Add(uri.Port);
    }
}
