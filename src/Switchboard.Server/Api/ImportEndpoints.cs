using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;
using Switchboard.Alerts;
using Switchboard.Channels;
using Switchboard.Migration;
using Switchboard.Server.Hosting;
using Switchboard.Server.Security;

namespace Switchboard.Server.Api;

/// <param name="Channels">Channel definitions as the preview returned them, possibly edited.</param>
/// <param name="Overwrite">Replace channels that already exist with the same id.</param>
/// <param name="Disable">Save every channel with enabled: false, so nothing starts listening or polling before it is reviewed.</param>
/// <param name="Configuration">Configuration map entries from a server export to add to configuration.json. Keys that exist
/// already keep their value unless <paramref name="Overwrite"/> is set.</param>
/// <param name="GlobalScripts">Global scripts from a server export. An existing script is replaced only with <paramref name="Overwrite"/>.</param>
/// <param name="Templates">Code template libraries. An existing template file is replaced only with <paramref name="Overwrite"/>.</param>
/// <param name="Alerts">Alert rules to add to alerts.json. A rule whose id exists already is replaced only with
/// <paramref name="Overwrite"/>.</param>
public sealed record MirthSaveRequest(IReadOnlyList<JsonElement> Channels, bool Overwrite = false, bool Disable = false,
    IReadOnlyList<Scripting.ConfigurationEntry>? Configuration = null, Scripting.GlobalScriptSet? GlobalScripts = null,
    IReadOnlyList<ImportedTemplate>? Templates = null, IReadOnlyList<AlertRule>? Alerts = null);

/// <summary>Importing Mirth Connect exports: a preview that converts without saving, and a save of the channels the
/// operator picked. Both are admin only, like every other change to the configuration.</summary>
public static class ImportEndpoints
{
    private const int MaxExportBytes = 32 * 1024 * 1024;

    public static void MapImport(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/import").RequireAuthorization(Roles.CanAdminister);

        // disable=true validates the channels as the save with disable will store them: a disabled listener may share a
        // port with a running one, so a channel the preview would otherwise refuse can still be saved for review
        api.MapPost("/mirth", async (HttpRequest request, ChannelRepository repo, bool? disable, CancellationToken ct) =>
        {
            if (request.ContentLength > MaxExportBytes)
                return Results.Problem($"The export is larger than {MaxExportBytes / 1024 / 1024} MB.", statusCode: 413);
            // Kestrel stops reading bodies at about 28 MB by default; a large server export is allowed up to the limit above
            if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
                bodyLimit.MaxRequestBodySize = MaxExportBytes;
            using var reader = new StreamReader(request.Body, Encoding.UTF8);
            var xml = await reader.ReadToEndAsync(ct);

            MirthImportResult result;
            try
            {
                result = MirthImporter.Import(xml);
            }
            catch (MirthImportException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["file"] = [ex.Message] });
            }

            var existing = repo.LoadChannels().Channels;
            var validation = MirthImportReport.Validate(result.Channels.Select(c => c.Definition).OfType<ChannelDefinition>()
                .Select(d => disable == true ? d with { Enabled = false } : d), existing, repo.ReservedPorts);
            return Results.Ok(new
            {
                channels = result.Channels.Select(c => new
                {
                    c.MirthId,
                    c.Name,
                    c.Id,
                    // the same JSON a channel file holds, so the console can show it and send it back unchanged
                    definition = c.Definition is null ? null : JsonNode.Parse(ChannelJson.Serialize(c.Definition)),
                    findings = c.Findings,
                    errors = validation.GetValueOrDefault(c.Id) ?? [],
                    exists = existing.Any(e => e.Id == c.Id),
                }),
                findings = result.Findings,
                configuration = result.Configuration,
                globalScripts = result.GlobalScripts,
                templates = result.Templates,
                alerts = result.Alerts,
            });
        });

        api.MapPost("/mirth/save", async (MirthSaveRequest req, ChannelRepository repo, EngineHost host, AlertMonitor monitor, CancellationToken ct) =>
        {
            var hasServerSettings = req.Configuration is { Count: > 0 } || req.GlobalScripts is not null || req.Templates is { Count: > 0 } || req.Alerts is { Count: > 0 };
            if (req.Channels is not { Count: > 0 } && !hasServerSettings)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["channels"] = ["Select at least one channel to save."] });
            var incoming = new List<ChannelDefinition>();
            foreach (var element in req.Channels ?? [])
            {
                try
                {
                    var channel = ChannelJson.Deserialize(element.GetRawText());
                    incoming.Add(req.Disable ? channel with { Enabled = false } : channel);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["channels"] = [ex.Message] });
                }
            }
            if (incoming.GroupBy(c => c.Id).Where(g => g.Count() > 1).Select(g => g.Key).ToList() is { Count: > 0 } twice)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["channels"] = [$"These ids appear more than once: {string.Join(", ", twice)}."] });

            var existing = repo.LoadChannels().Channels;
            var conflicts = incoming.Where(c => existing.Any(e => e.Id == c.Id)).Select(c => c.Id).ToList();
            if (conflicts.Count > 0 && !req.Overwrite)
                return Results.Problem($"These channels already exist: {string.Join(", ", conflicts)}. Save again with overwrite to replace them.", statusCode: 409);

            // all or nothing: a half-imported set of channels that route to each other is harder to reason about than none
            var invalid = MirthImportReport.Validate(incoming, existing, repo.ReservedPorts).Where(v => v.Value.Count > 0).ToDictionary(v => v.Key, v => v.Value.ToArray());
            if (invalid.Count > 0) return Results.ValidationProblem(invalid);

            var configuration = req.Configuration ?? [];
            if (Scripting.ConfigurationMap.Validate(configuration) is { Count: > 0 } configProblems)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["configuration"] = [.. configProblems] });
            var scripts = Scripting.GlobalScriptSet.Names.Select(n => (Name: n, Code: req.GlobalScripts?.Get(n))).Where(s => !string.IsNullOrWhiteSpace(s.Code)).ToList();
            if (scripts.Select(s => Scripting.ScriptHost.Validate(s.Code!) is { } e ? $"global/{s.Name}.js: {e}" : null).OfType<string>().ToList() is { Count: > 0 } scriptProblems)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["globalScripts"] = [.. scriptProblems] });
            IReadOnlyList<Scripting.ConfigurationEntry> currentConfiguration;
            try
            {
                currentConfiguration = repo.LoadConfiguration();
            }
            catch (JsonException ex)
            {
                return Results.Problem($"configuration.json cannot be read; nothing was saved. Fix the file and save again: {ex.Message}", statusCode: 409);
            }

            var templates = req.Templates ?? [];
            var templateProblems = templates.Select(t => !ChannelValidator.IsValidId(t.Name) ? $"'{t.Name}' is not a template name: use lower-case letters, digits and dashes."
                    : Scripting.ScriptHost.Validate(t.Code) is { } e && !e.Contains("Illegal return", StringComparison.Ordinal) ? $"templates/{t.Name}.js: {e}" : null)
                .OfType<string>().ToList();
            if (templateProblems.Count > 0) return Results.ValidationProblem(new Dictionary<string, string[]> { ["templates"] = [.. templateProblems] });

            AlertFile? alerts = null;
            var alertCount = 0;
            if (req.Alerts is { Count: > 0 } incomingRules)
            {
                AlertFile current;
                try
                {
                    current = repo.LoadAlertsText() is { } text ? AlertJson.Deserialize(text) : new AlertFile();
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    return Results.Problem($"alerts.json cannot be read; nothing was saved. Fix the file and save again: {ex.Message}", statusCode: 409);
                }
                var added = incomingRules.Where(r => req.Overwrite || current.Alerts.All(a => a.Id != r.Id)).ToList();
                alertCount = added.Count;
                alerts = new AlertFile { Alerts = [.. current.Alerts.Where(a => added.All(r => r.Id != a.Id)), .. added] };
                var channelIds = existing.Select(c => c.Id).Concat(incoming.Select(c => c.Id)).Distinct(StringComparer.Ordinal);
                if (AlertJson.Validate(alerts, channelIds, monitor.Mail.Host is not null) is { Count: > 0 } alertProblems)
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["alerts"] = [.. alertProblems] });
            }

            foreach (var channel in incoming) repo.Save(channel);
            var addedKeys = configuration.Where(e => req.Overwrite || currentConfiguration.All(c => c.Key != e.Key)).ToList();
            if (addedKeys.Count > 0)
                repo.SaveConfiguration(currentConfiguration.Where(c => addedKeys.All(a => a.Key != c.Key)).Concat(addedKeys));
            var existingScripts = repo.LoadGlobalScripts();
            var writtenScripts = scripts.Where(s => req.Overwrite || !existingScripts.ContainsKey(s.Name)).ToList();
            foreach (var (name, code) in writtenScripts) repo.SaveGlobalScript(name, code!);
            var existingTemplates = repo.LoadTemplates();
            var writtenTemplates = templates.Where(t => req.Overwrite || !existingTemplates.ContainsKey(t.Name)).ToList();
            foreach (var template in writtenTemplates) repo.SaveTemplate(template.Name, template.Code);
            if (alerts is not null) repo.SaveAlerts(AlertJson.Serialize(alerts));
            await host.SyncAsync(ct);
            return Results.Ok(new
            {
                saved = incoming.Select(c => c.Id),
                configuration = addedKeys.Count,
                globalScripts = writtenScripts.Select(s => s.Name),
                templates = writtenTemplates.Select(t => t.Name),
                alerts = alertCount,
            });
        });
    }
}
