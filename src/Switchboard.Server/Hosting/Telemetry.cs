using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Switchboard.Pipeline;

namespace Switchboard.Server.Hosting;

/// <summary><c>Switchboard:Telemetry</c>: OpenTelemetry export of traces and metrics.</summary>
public sealed class TelemetryOptions
{
    /// <summary>Off by default: nothing listens to the pipeline's spans and instruments, so they cost nothing.</summary>
    public bool Enabled { get; set; }

    /// <summary>OTLP/gRPC collector, e.g. <c>http://localhost:4317</c>. Empty uses the exporter's default, which also
    /// honours the standard <c>OTEL_EXPORTER_OTLP_*</c> environment variables.</summary>
    public string? OtlpEndpoint { get; set; }

    public string ServiceName { get; set; } = "switchboard";

    /// <summary>Link from the console's message detail to the trace, e.g. <c>http://localhost:16686/trace/{traceId}</c>.
    /// Independent of <see cref="Enabled"/>: another Switchboard instance may be the one exporting.</summary>
    public string? TraceUrlTemplate { get; set; }
}

public static class TelemetrySetup
{
    public static IServiceCollection AddSwitchboardTelemetry(this IServiceCollection services, TelemetryOptions options)
    {
        if (!options.Enabled) return services;
        // the exporter would otherwise fail deep inside host startup with a bare UriFormatException
        if (options.OtlpEndpoint is { Length: > 0 } endpoint
            && !(Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"))
            throw new InvalidOperationException(
                $"Switchboard:Telemetry:OtlpEndpoint '{endpoint}' is not an http or https URL, such as http://localhost:4317.");

        var version = typeof(TelemetrySetup).Assembly.GetName().Version?.ToString(3);
        services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(options.ServiceName, serviceVersion: version))
            .WithTracing(t => t
                .AddSource(SwitchboardTelemetry.Name)
                .AddAspNetCoreInstrumentation(o => o.Filter = ctx => !IsScrape(ctx.Request.Path))
                .AddHttpClientInstrumentation()
                .AddOtlpExporter(o => Configure(o, options)))
            .WithMetrics(m => m
                .AddMeter(SwitchboardTelemetry.Name)
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddOtlpExporter(o => Configure(o, options)));
        return services;
    }

    /// <summary>What the console needs to link a message to its trace.</summary>
    public static void MapTelemetry(this IEndpointRouteBuilder app) =>
        app.MapGet("/api/telemetry", (Microsoft.Extensions.Options.IOptions<Security.SwitchboardOptions> options) => Results.Ok(new
        {
            enabled = options.Value.Telemetry.Enabled,
            traceUrlTemplate = options.Value.Telemetry.TraceUrlTemplate is { Length: > 0 } t ? t : null,
        }));

    // health probes and Prometheus scrapes arrive every few seconds and would drown the traces that matter
    private static bool IsScrape(PathString path) => path.StartsWithSegments("/health") || path.StartsWithSegments("/metrics");

    private static void Configure(OtlpExporterOptions exporter, TelemetryOptions options)
    {
        if (options.OtlpEndpoint is { Length: > 0 } endpoint) exporter.Endpoint = new Uri(endpoint);
    }
}
