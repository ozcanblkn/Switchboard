using System.Text.Json;
using Microsoft.Extensions.Options;
using Switchboard.Alerts;
using Switchboard.Channels;
using Switchboard.Pipeline;
using Switchboard.Scripting;
using Switchboard.Server.Security;
using Switchboard.Storage;

namespace Switchboard.Server.Hosting;

/// <summary>Problems found while loading configuration, shown on the dashboard.</summary>
public sealed class ConfigurationState
{
    private volatile IReadOnlyList<ChannelLoadError> _channelErrors = [];
    private volatile IReadOnlyDictionary<string, string> _templateErrors = new Dictionary<string, string>();

    public IReadOnlyList<ChannelLoadError> ChannelErrors { get => _channelErrors; set => _channelErrors = value; }
    public IReadOnlyDictionary<string, string> TemplateErrors { get => _templateErrors; set => _templateErrors = value; }
    public DateTimeOffset? LoadedAt { get; set; }
    public string? AlertsError { get; set; }
    public string? ConfigurationError { get; set; }
    private volatile IReadOnlyDictionary<string, string> _globalScriptErrors = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> GlobalScriptErrors { get => _globalScriptErrors; set => _globalScriptErrors = value; }
}

/// <summary>
/// Starts the engine: store, code templates, lookup tables, then every channel. Watches the config directory and
/// redeploys only the channels whose files actually changed, so a <c>git pull</c> on the server is a deployment.
/// </summary>
public sealed class EngineHost(ChannelEngine engine, ChannelRepository repository, ConfigurationState state, AlertMonitor alerts,
    IOptions<SwitchboardOptions> options, ILogger<EngineHost> log) : BackgroundService
{
    private readonly SemaphoreSlim _sync = new(1, 1);

    // The store is created before the server starts listening (hosted services start first), so an early request
    // to the dashboard or /metrics never meets a database without its tables.
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await engine.Store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        repository.EnsureCreated();
        await SyncAsync(ct).ConfigureAwait(false);
        await engine.Store.AddEventAsync("info", null, $"Engine started with {engine.Channels.Count} channels", ct).ConfigureAwait(false);

        if (!options.Value.WatchConfig) return;
        using var watcher = new FileSystemWatcher(repository.Root) { IncludeSubdirectories = true, EnableRaisingEvents = true };
        var changed = 0;
        void OnChange(object? _, FileSystemEventArgs e)
        {
            if (!e.FullPath.EndsWith(".tmp", StringComparison.Ordinal)) Interlocked.Exchange(ref changed, 1);
        }
        watcher.Changed += OnChange;
        watcher.Created += OnChange;
        watcher.Deleted += OnChange;
        watcher.Renamed += (s, e) => OnChange(s, e);

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(750)); // debounce: editors write files in several steps
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (Interlocked.Exchange(ref changed, 0) == 1) await SyncAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Brings the engine in line with the files: deploys new and changed channels, undeploys removed ones.</summary>
    public async Task SyncAsync(CancellationToken ct)
    {
        await _sync.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            state.TemplateErrors = engine.Templates.Load(repository.LoadTemplates());
            foreach (var (name, error) in state.TemplateErrors) log.LogError("Code template {Template}: {Error}", name, error);
            engine.Lookups.Load(repository.LoadLookups());
            await LoadServerConfigurationAsync(ct).ConfigureAwait(false);

            var (channels, errors) = repository.LoadChannels();
            var invalid = new List<ChannelLoadError>(errors);
            // dependencies first, so a channel that routes to another finds it running
            foreach (var channel in ChannelEngine.DeployOrder(channels))
            {
                var problems = ChannelValidator.Validate(channel, channels, repository.ReservedPorts);
                if (problems.Count > 0)
                {
                    invalid.Add(new ChannelLoadError(channel.Id + ".json", string.Join(" ", problems)));
                    continue;
                }
                var deployed = engine.Find(channel.Id);
                if (deployed is not null && ChannelJson.Serialize(deployed.Definition) == ChannelJson.Serialize(channel)) continue;
                await engine.DeployAsync(channel, ct).ConfigureAwait(false);
            }
            // A file that exists but does not parse (an editor mid-save, a typo) must not take its running channel down:
            // the channel keeps its last good definition until the file is fixed or deleted.
            var unreadable = errors.Select(e => Path.GetFileNameWithoutExtension(e.File)).ToHashSet(StringComparer.Ordinal);
            foreach (var gone in engine.Channels.Where(c => channels.All(x => x.Id != c.Definition.Id) && !unreadable.Contains(c.Definition.Id)).ToList())
                await engine.UndeployAsync(gone.Definition.Id, ct).ConfigureAwait(false);

            foreach (var e in invalid.Where(e => state.ChannelErrors.All(old => old != e)))
            {
                log.LogError("Channel file {File}: {Error}", e.File, e.Error);
                await engine.Store.AddEventAsync("error", null, $"{e.File}: {e.Error}", ct).ConfigureAwait(false);
            }
            state.ChannelErrors = invalid;
            await LoadAlertsAsync(ct).ConfigureAwait(false);
            state.LoadedAt = DateTimeOffset.UtcNow;
        }
        finally
        {
            _sync.Release();
        }
    }

    /// <summary>The configuration map and the global scripts. They are loaded before the channels, whose deploy scripts
    /// may read them. A map that does not parse keeps the previous values; a global script that does not compile is
    /// left out until it is fixed.</summary>
    private async Task LoadServerConfigurationAsync(CancellationToken ct)
    {
        string? error = null;
        try
        {
            var entries = repository.LoadConfiguration();
            var problems = ConfigurationMap.Validate(entries);
            if (problems.Count > 0) error = string.Join(" ", problems);
            else engine.Configuration.Load(entries);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            error = ex.Message;
        }
        if (error is not null && error != state.ConfigurationError)
        {
            log.LogError("configuration.json: {Error}", error);
            await engine.Store.AddEventAsync("error", null, $"configuration.json: {error}", ct).ConfigureAwait(false);
        }
        state.ConfigurationError = error;

        var (scripts, scriptErrors) = GlobalScriptSet.FromSources(repository.LoadGlobalScripts());
        engine.GlobalScripts.Current = scripts;
        foreach (var (name, scriptError) in scriptErrors.Where(e => state.GlobalScriptErrors.GetValueOrDefault(e.Key) != e.Value))
        {
            log.LogError("Global script {Name}: {Error}", name, scriptError);
            await engine.Store.AddEventAsync("error", null, $"global/{name}.js: {scriptError}", ct).ConfigureAwait(false);
        }
        state.GlobalScriptErrors = scriptErrors;
    }

    /// <summary>Alert rules that do not parse or validate keep the previous rules running, like channels do.</summary>
    private async Task LoadAlertsAsync(CancellationToken ct)
    {
        string? error = null;
        try
        {
            var text = repository.LoadAlertsText();
            var file = text is null ? new AlertFile() : AlertJson.Deserialize(text);
            var problems = AlertJson.Validate(file, engine.Channels.Select(c => c.Definition.Id), alerts.Mail.Host is not null);
            if (problems.Count > 0) error = string.Join(" ", problems);
            else alerts.Load(file.Alerts);
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException)
        {
            error = ex.Message;
        }
        if (error is not null && error != state.AlertsError)
        {
            log.LogError("alerts.json: {Error}", error);
            await engine.Store.AddEventAsync("error", null, $"alerts.json: {error}", ct).ConfigureAwait(false);
        }
        state.AlertsError = error;
    }

    public override void Dispose()
    {
        _sync.Dispose();
        base.Dispose();
    }
}

/// <summary>Deletes messages past each channel's retention, in small batches, once per interval. On a public demo
/// everything older than <see cref="DemoOptions.ResetHours"/> goes, events included, so the store stays small.</summary>
public sealed class Pruner(ChannelEngine engine, IOptions<SwitchboardOptions> options, ILogger<Pruner> log) : BackgroundService
{
    /// <summary>A demo prunes at least this often, so data never outlives ResetHours by much.</summary>
    public const int DemoIntervalMinutes = 10;

    /// <summary>The moment before which a channel's messages are deleted, or null to keep them.</summary>
    public static DateTimeOffset? Cutoff(StorageSettings storage, DemoOptions demo, DateTimeOffset now) =>
        demo.Enabled ? now - ResetAge(demo)
        : storage.RetainDays > 0 ? now.AddDays(-storage.RetainDays)
        : null;

    /// <summary>The moment before which a channel's message content is cleared, or null when content lives as long as
    /// the message. A demo deletes whole messages sooner anyway.</summary>
    public static DateTimeOffset? ContentCutoff(StorageSettings storage, DemoOptions demo, DateTimeOffset now) =>
        !demo.Enabled && storage.RetainContentDays > 0 ? now.AddDays(-storage.RetainContentDays) : null;

    /// <summary>The moment before which engine events are deleted, or null to keep them.</summary>
    public static DateTimeOffset? EventCutoff(SwitchboardOptions settings, DateTimeOffset now) =>
        settings.Demo.Enabled ? now - ResetAge(settings.Demo)
        : settings.EventRetainDays > 0 ? now.AddDays(-settings.EventRetainDays)
        : null;

    private static TimeSpan ResetAge(DemoOptions demo) => TimeSpan.FromHours(Math.Max(1, demo.ResetHours));

    public static TimeSpan Interval(SwitchboardOptions settings) => TimeSpan.FromMinutes(Math.Max(1,
        settings.Demo.Enabled ? Math.Min(settings.PruneIntervalMinutes, DemoIntervalMinutes) : settings.PruneIntervalMinutes));

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var demo = options.Value.Demo;
        using var timer = new PeriodicTimer(Interval(options.Value));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var c in engine.Channels)
                {
                    var contentCutoff = ContentCutoff(c.Definition.Storage, demo, now);
                    if (contentCutoff is { } clearBefore)
                    {
                        var cleared = await engine.Store.PruneContentAsync(c.Definition.Id, clearBefore, c.Definition.Storage.KeepErrors && !demo.Enabled, ct).ConfigureAwait(false);
                        if (cleared > 0)
                        {
                            log.LogInformation("Cleared the content of {Count} messages in {Channel}", cleared, c.Definition.Id);
                            await engine.Store.AddEventAsync("info", c.Definition.Id, $"Cleared the content of {cleared} messages older than {c.Definition.Storage.RetainContentDays} days", ct).ConfigureAwait(false);
                        }
                    }
                    var cutoff = Cutoff(c.Definition.Storage, demo, now);
                    if (cutoff is { } deleteBefore)
                    {
                        var removed = await engine.Store.PruneAsync(c.Definition.Id, deleteBefore, c.Definition.Storage.KeepErrors && !demo.Enabled, ct).ConfigureAwait(false);
                        if (removed > 0)
                        {
                            log.LogInformation("Pruned {Count} messages from {Channel}", removed, c.Definition.Id);
                            var age = demo.Enabled ? $"{ResetAge(demo).TotalHours:0} hours" : $"{c.Definition.Storage.RetainDays} days";
                            await engine.Store.AddEventAsync("info", c.Definition.Id, $"Pruned {removed} messages older than {age}", ct).ConfigureAwait(false);
                        }
                    }
                    if (engine.Attachments is { } attachments && (contentCutoff ?? cutoff) is { } attachmentsBefore)
                    {
                        try
                        {
                            // attachments are content: they go with it, and a deleted message has none
                            var folders = await attachments.PruneAsync(c.Definition.Id, attachmentsBefore, engine.Store.HasContentAsync, ct).ConfigureAwait(false);
                            if (folders > 0) log.LogInformation("Deleted the attachments of {Count} pruned messages from {Channel}", folders, c.Definition.Id);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            log.LogWarning("Pruning attachments of {Channel}: {Error}", c.Definition.Id, ex.Message); // tried again next time
                        }
                    }
                }
                if (EventCutoff(options.Value, now) is { } eventCutoff)
                    await engine.Store.PruneEventsAsync(eventCutoff, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}

/// <summary>Evaluates alert rules on a timer.</summary>
public sealed class AlertService(AlertMonitor monitor, IOptions<SwitchboardOptions> options, ILogger<AlertService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, options.Value.AlertCheckSeconds)));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await monitor.EvaluateAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Evaluating alerts failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}

/// <summary>Stops channels cleanly on shutdown so senders get their last ACKs and queues are left consistent.</summary>
public sealed class EngineShutdown(ChannelEngine engine) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken) => await engine.DisposeAsync().ConfigureAwait(false);
}

public static class StatusExtensions
{
    public static long Total(this IReadOnlyDictionary<string, ChannelStatistics> stats, Func<ChannelStatistics, long> f) => stats.Values.Sum(f);
}
