using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Switchboard.Channels;
using Switchboard.Connectors;
using Switchboard.Pipeline;
using Switchboard.Server.Api;

namespace Switchboard.Server.Hosting;

/// <summary>
/// Kestrel listeners for HTTP sources with a port of their own, one small web host per channel, started and stopped
/// with it. Each host serves only the channel's context path and nothing of the console or the API, so opening a port
/// for a partner exposes that one endpoint. Requests go through the same code as the sources under /in/.
/// </summary>
public sealed class DedicatedHttpListeners(ILoggerFactory loggers) : IHttpListenerFactory
{
    private readonly ILogger _log = loggers.CreateLogger<DedicatedHttpListeners>();

    public async Task<IAsyncDisposable> StartAsync(string channelId, HttpSource settings, MessageHandler handler, CancellationToken ct)
    {
        var port = settings.Port ?? throw new ArgumentException("The source has no port of its own.", nameof(settings));
        var certificate = settings.Tls is { } tls ? LoadCertificate(tls) : null;
        // an empty builder reads no appsettings and no ASPNETCORE_URLS, which belong to the main server
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ApplicationName = typeof(DedicatedHttpListeners).Assembly.GetName().Name });
        builder.Services.AddSingleton(loggers);
        builder.Services.AddLogging();
        builder.WebHost.UseKestrelCore().ConfigureKestrel(o =>
        {
            o.AddServerHeader = false;
            o.Listen(IPAddress.Parse(settings.Host), port, listen =>
            {
                if (certificate is not null) listen.UseHttps(certificate);
            });
        });
        var app = builder.Build();
        var context = "/" + settings.Path.Trim('/');
        app.Run(async http =>
        {
            var request = http.Request;
            var path = request.Path.Value ?? "/";
            if (!InContext(path, context))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (!HttpMethods.IsPost(request.Method) && !HttpMethods.IsPut(request.Method))
            {
                http.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                http.Response.Headers.Allow = "POST, PUT";
                return;
            }
            var result = await InboundEndpoints.ReceiveAsync(request, settings, handler, path, http.RequestAborted);
            await result.ExecuteAsync(http);
        });
        try
        {
            await app.StartAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            await app.DisposeAsync().ConfigureAwait(false);
            certificate?.Dispose();
            // Kestrel wraps a taken port in an IOException whose text names the address; say what to do about it
            throw new InvalidOperationException(ex.InnerException is System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.AddressAlreadyInUse }
                || ex.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase)
                ? $"Port {port} on {settings.Host} is already in use by another program; choose another source.port or stop that program."
                : $"Cannot listen on {settings.Host}:{port}: {ex.Message}", ex);
        }
        _log.LogInformation("[{Channel}] listening on {Endpoint}", channelId, HttpSourceConnector.Describe(settings));
        return new Listener(app, certificate);
    }

    /// <summary>The context path itself and everything below it, compared without case as the /in/ routes are.</summary>
    internal static bool InContext(string path, string context) =>
        context == "/"
        || path.Equals(context, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(context + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>A .pfx file, or a PEM certificate with its key file; paths and the password may be ${env:NAME}.</summary>
    internal static X509Certificate2 LoadCertificate(ListenerTls tls)
    {
        var path = Template.ResolveEnvironment(tls.CertificatePath);
        var password = tls.CertificatePassword is { Length: > 0 } p ? Template.ResolveEnvironment(p) : null;
        try
        {
            if (tls.KeyPath is { Length: > 0 } keyPath)
            {
                var key = Template.ResolveEnvironment(keyPath);
                using var pem = password is null ? X509Certificate2.CreateFromPemFile(path, key) : X509Certificate2.CreateFromEncryptedPemFile(path, password, key);
                // Windows' TLS stack cannot use the ephemeral key of a PEM certificate; a PKCS#12 round trip fixes that everywhere
                return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
            }
            return X509CertificateLoader.LoadPkcs12FromFile(path, password);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Cannot load the TLS certificate {path}: {ex.Message}", ex);
        }
    }

    private sealed class Listener(WebApplication app, X509Certificate2? certificate) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            // requests in flight get a moment to finish, as MLLP connections do when a channel stops
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await app.StopAsync(grace.Token).ConfigureAwait(false);
            }
            finally
            {
                await app.DisposeAsync().ConfigureAwait(false);
                certificate?.Dispose();
            }
        }
    }
}
