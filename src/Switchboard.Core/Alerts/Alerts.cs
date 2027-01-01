using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Switchboard.Channels;
using Switchboard.Connectors;
using Switchboard.Pipeline;

namespace Switchboard.Alerts;

public enum AlertCondition { Error, QueueDepth, Inactivity }

/// <summary>
/// One rule from <c>alerts.json</c>. <see cref="Channels"/> holds channel ids or <c>tag:name</c>; empty means every channel.
/// </summary>
public sealed record AlertRule
{
    public required string Id { get; init; }
    public string? Name { get; init; }
    public bool Enabled { get; init; } = true;
    public required AlertCondition Condition { get; init; }
    public IReadOnlyList<string> Channels { get; init; } = [];
    /// <summary>Queue depth: messages waiting in one destination before the rule fires.</summary>
    public int Threshold { get; init; } = 100;
    /// <summary>Inactivity: minutes without a received message.</summary>
    public int Minutes { get; init; } = 30;
    /// <summary>Local time window the rule applies in, e.g. <c>07:00-19:00</c>; a window may cross midnight. Null is always.</summary>
    public string? ActiveHours { get; init; }
    /// <summary>Days the rule applies on (<c>mon</c>..<c>sun</c>); empty is every day.</summary>
    public IReadOnlyList<string> ActiveDays { get; init; } = [];
    /// <summary>At most one notification per channel (and destination) in this many minutes; errors in between are
    /// counted and reported together.</summary>
    public int ThrottleMinutes { get; init; } = 15;
    /// <summary>Also notify when a queue drains or messages start arriving again.</summary>
    public bool NotifyResolved { get; init; } = true;
    public required IReadOnlyList<AlertAction> Actions { get; init; }

    public string DisplayName => Name ?? Id;
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(EmailAction), "email")]
[JsonDerivedType(typeof(WebhookAction), "webhook")]
[JsonDerivedType(typeof(ChannelAction), "channel")]
public abstract record AlertAction;

/// <summary>Sent through the server's <c>Switchboard:Smtp</c> settings.</summary>
public sealed record EmailAction(string To) : AlertAction;

/// <summary>POSTs the notice as JSON (Slack, Teams and most paging tools accept a webhook).</summary>
public sealed record WebhookAction(string Url) : AlertAction
{
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
}

/// <summary>Routes the notice, as JSON, into a channel: an interface can then reformat it, log it to a database or
/// send it anywhere a destination can reach.</summary>
public sealed record ChannelAction(string Channel) : AlertAction;

public sealed record AlertFile
{
    public IReadOnlyList<AlertRule> Alerts { get; init; } = [];
}

/// <summary>What a rule reports. <see cref="Destination"/> is set for queue depth alerts.</summary>
public sealed record AlertNotice(string RuleId, string RuleName, AlertCondition Condition, string ChannelId, string? Destination,
    bool Resolved, string Subject, string Text, DateTimeOffset At, long? MessageId = null);

public sealed record AlertDelivery(string Action, bool Ok, string? Error);

public sealed record AlertHistoryEntry(AlertNotice Notice, IReadOnlyList<AlertDelivery> Deliveries);

/// <summary>Server-wide SMTP settings for e-mail alerts.</summary>
public sealed record AlertMailSettings
{
    public string? Host { get; init; }
    public int Port { get; init; } = 587;
    public SmtpSecurity Security { get; init; } = SmtpSecurity.Auto;
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string From { get; init; } = "switchboard@localhost";
}

public static partial class AlertJson
{
    public static readonly JsonSerializerOptions Options = new(ChannelJson.Options);

    /// <summary>For notices sent over the wire.</summary>
    public static readonly JsonSerializerOptions Compact = new(ChannelJson.Options) { WriteIndented = false };

    public static AlertFile Deserialize(string json) =>
        JsonSerializer.Deserialize<AlertFile>(json, Options) ?? throw new JsonException("The file is empty.");

    public static string Serialize(AlertFile file) => JsonSerializer.Serialize(file, Options);

    public static IReadOnlyList<string> Validate(AlertFile file, IEnumerable<string> channelIds, bool smtpConfigured)
    {
        var errors = new List<string>();
        var channels = channelIds.ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (rule, i) in file.Alerts.Select((r, i) => (r, i)))
        {
            var at = $"alerts[{i}]";
            if (!ChannelValidator.IsValidId(rule.Id ?? "")) errors.Add($"{at}.id must be lower-case letters, digits and dashes.");
            else if (!seen.Add(rule.Id!)) errors.Add($"{at}.id '{rule.Id}' is used twice.");
            if (rule.Condition == AlertCondition.QueueDepth && rule.Threshold < 1) errors.Add($"{at}.threshold must be at least 1.");
            if (rule.Condition == AlertCondition.Inactivity && rule.Minutes < 1) errors.Add($"{at}.minutes must be at least 1.");
            if (rule.ThrottleMinutes < 0) errors.Add($"{at}.throttleMinutes cannot be negative.");
            if (rule.ActiveHours is { } hours && ParseHours(hours) is null) errors.Add($"{at}.activeHours '{hours}' is not a HH:mm-HH:mm range.");
            foreach (var day in rule.ActiveDays.Where(d => ParseDay(d) is null)) errors.Add($"{at}.activeDays: '{day}' is not a day (mon..sun).");
            foreach (var c in rule.Channels.Where(c => !c.StartsWith("tag:", StringComparison.Ordinal) && !channels.Contains(c)))
                errors.Add($"{at}.channels: no channel '{c}'.");
            if (rule.Actions is not { Count: > 0 }) errors.Add($"{at}.actions: add at least one action.");
            foreach (var (action, j) in (rule.Actions ?? []).Select((a, j) => (a, j)))
            {
                switch (action)
                {
                    case EmailAction e when string.IsNullOrWhiteSpace(e.To):
                        errors.Add($"{at}.actions[{j}].to is required."); break;
                    case EmailAction when !smtpConfigured:
                        errors.Add($"{at}.actions[{j}]: e-mail alerts need Switchboard:Smtp:Host in the server settings."); break;
                    case WebhookAction w when !Uri.TryCreate(w.Url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"):
                        errors.Add($"{at}.actions[{j}].url must be an http(s) URL."); break;
                    case ChannelAction c when !channels.Contains(c.Channel):
                        errors.Add($"{at}.actions[{j}]: no channel '{c.Channel}'."); break;
                }
            }
        }
        return errors;
    }

    internal static (TimeOnly From, TimeOnly To)? ParseHours(string text)
    {
        var m = HoursRegex().Match(text);
        return m.Success && TimeOnly.TryParseExact(m.Groups[1].Value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
                         && TimeOnly.TryParseExact(m.Groups[2].Value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to)
            ? (from, to) : null;
    }

    internal static DayOfWeek? ParseDay(string text) => text.Trim().ToLowerInvariant() switch
    {
        "mon" or "monday" => DayOfWeek.Monday,
        "tue" or "tuesday" => DayOfWeek.Tuesday,
        "wed" or "wednesday" => DayOfWeek.Wednesday,
        "thu" or "thursday" => DayOfWeek.Thursday,
        "fri" or "friday" => DayOfWeek.Friday,
        "sat" or "saturday" => DayOfWeek.Saturday,
        "sun" or "sunday" => DayOfWeek.Sunday,
        _ => null,
    };

    [GeneratedRegex(@"^\s*(\d{2}:\d{2})\s*-\s*(\d{2}:\d{2})\s*$")]
    private static partial Regex HoursRegex();
}

/// <summary>
/// Evaluates the alert rules against the message store and the running channels. Call <see cref="EvaluateAsync"/>
/// on a timer; notices go out through the rule's actions and are kept in <see cref="History"/>.
/// </summary>
public sealed class AlertMonitor(ChannelEngine engine, HttpClient http, ILogger<AlertMonitor> log, TimeProvider? time = null)
{
    private const int HistorySize = 200;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentQueue<AlertHistoryEntry> _history = new();
    private readonly Dictionary<string, DateTimeOffset> _lastSent = [];
    private readonly Dictionary<string, (long Count, string? LastError, long LastMessageId)> _pendingErrors = [];
    private readonly HashSet<string> _active = [];
    private readonly SemaphoreSlim _lock = new(1, 1);
    private DateTimeOffset? _checkpoint;
    private volatile IReadOnlyList<AlertRule> _rules = [];

    public IReadOnlyList<AlertRule> Rules => _rules;

    public AlertMailSettings Mail { get; set; } = new();

    public IReadOnlyList<AlertHistoryEntry> History => [.. _history.Reverse()];

    /// <summary>Replaces the rules. State of rules that still exist (throttling, open conditions) is kept.</summary>
    public void Load(IReadOnlyList<AlertRule> rules) => _rules = rules;

    public async Task EvaluateAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _time.GetUtcNow();
            var since = _checkpoint ?? now;
            _checkpoint = now;
            var rules = _rules.Where(r => r.Enabled).ToList();
            if (rules.Count == 0) return;

            var status = await engine.StatusAsync(ct).ConfigureAwait(false);
            var errors = rules.Any(r => r.Condition == AlertCondition.Error)
                ? await engine.Store.ErrorsSinceAsync(since, ct).ConfigureAwait(false) : [];
            var stats = rules.Any(r => r.Condition == AlertCondition.Inactivity)
                ? await engine.Store.StatisticsAsync(ct).ConfigureAwait(false) : null;

            var notices = new List<(AlertRule Rule, AlertNotice Notice)>();
            foreach (var rule in rules)
            {
                var channels = status.Where(c => Matches(rule, c)).ToList();
                var inWindow = IsActive(rule, now);
                switch (rule.Condition)
                {
                    case AlertCondition.Error:
                        foreach (var e in errors.Where(e => channels.Any(c => c.Id == e.ChannelId)))
                        {
                            var key = $"{rule.Id}|{e.ChannelId}";
                            var p = _pendingErrors.GetValueOrDefault(key);
                            _pendingErrors[key] = (p.Count + e.Count, e.LastError ?? p.LastError, e.LastMessageId);
                        }
                        foreach (var c in channels)
                        {
                            var key = $"{rule.Id}|{c.Id}";
                            if (!_pendingErrors.TryGetValue(key, out var p) || !inWindow || Throttled(rule, key, now)) continue;
                            _pendingErrors.Remove(key);
                            var count = p.Count == 1 ? "1 error" : $"{p.Count} errors";
                            notices.Add((rule, Notice(rule, c.Id, null, false, $"{c.Name}: {count}",
                                $"{count} in channel {c.Name} ({c.Id}).\nLast error: {p.LastError}", now, p.LastMessageId)));
                            _lastSent[key] = now;
                        }
                        break;

                    case AlertCondition.QueueDepth:
                        foreach (var c in channels)
                        foreach (var d in c.Destinations)
                        {
                            var key = $"{rule.Id}|{c.Id}|{d.Name}";
                            var depth = d.QueueDepth;
                            if (depth >= rule.Threshold)
                            {
                                var opened = _active.Add(key);
                                if (!inWindow || (!opened && Throttled(rule, key, now))) continue;
                                notices.Add((rule, Notice(rule, c.Id, d.Name, false, $"{c.Name} / {d.Name}: {depth} queued",
                                    $"{depth} messages are waiting for destination {d.Name} of channel {c.Name} (threshold {rule.Threshold}).\nLast error: {d.LastError ?? "none"}", now)));
                                _lastSent[key] = now;
                            }
                            else if (_active.Remove(key) && rule.NotifyResolved && _lastSent.ContainsKey(key))
                            {
                                notices.Add((rule, Notice(rule, c.Id, d.Name, true, $"{c.Name} / {d.Name}: queue back to {depth}",
                                    $"The queue of destination {d.Name} in channel {c.Name} is back to {depth} messages.", now)));
                                _lastSent.Remove(key);
                            }
                        }
                        break;

                    case AlertCondition.Inactivity:
                        foreach (var c in channels.Where(c => c.State == ChannelState.Started))
                        {
                            var key = $"{rule.Id}|{c.Id}";
                            var last = stats?.GetValueOrDefault(c.Id)?.LastMessageAt;
                            var reference = Max(last, c.StartedAt) ?? now;
                            var quiet = now - reference;
                            if (quiet >= TimeSpan.FromMinutes(rule.Minutes))
                            {
                                var opened = _active.Add(key);
                                if (!inWindow || (!opened && Throttled(rule, key, now))) continue;
                                                var since2 = last is null ? "since it started" : $"since {last.Value.ToLocalTime():yyyy-MM-dd HH:mm}";
                                notices.Add((rule, Notice(rule, c.Id, null, false, $"{c.Name}: no messages for {Minutes(quiet)}",
                                    $"Channel {c.Name} has not received a message {since2} ({Minutes(quiet)}).", now)));
                                _lastSent[key] = now;
                            }
                            else if (_active.Remove(key) && rule.NotifyResolved && _lastSent.ContainsKey(key))
                            {
                                notices.Add((rule, Notice(rule, c.Id, null, true, $"{c.Name}: receiving again",
                                    $"Channel {c.Name} is receiving messages again.", now)));
                                _lastSent.Remove(key);
                            }
                        }
                        break;
                }
            }

            foreach (var (rule, notice) in notices) await DispatchAsync(rule, notice, ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Sends a test notice through a rule's actions.</summary>
    public async Task<AlertHistoryEntry> TestAsync(AlertRule rule, CancellationToken ct)
    {
        var notice = Notice(rule, "test", null, false, "Test alert", $"A test of alert rule {rule.DisplayName}. No action is needed.", _time.GetUtcNow());
        return await DispatchAsync(rule, notice, ct).ConfigureAwait(false);
    }

    private static string Minutes(TimeSpan t) => t.TotalMinutes < 90 ? $"{(int)t.TotalMinutes} min" : $"{t.TotalHours:0.#} h";

    private static DateTimeOffset? Max(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null ? a : a > b ? a : b;

    private static AlertNotice Notice(AlertRule rule, string channel, string? destination, bool resolved, string subject, string text, DateTimeOffset at, long? messageId = null) =>
        new(rule.Id, rule.DisplayName, rule.Condition, channel, destination, resolved, (resolved ? "Resolved: " : "") + subject, text, at, messageId);

    private bool Throttled(AlertRule rule, string key, DateTimeOffset now) =>
        _lastSent.TryGetValue(key, out var last) && now - last < TimeSpan.FromMinutes(rule.ThrottleMinutes);

    private static bool Matches(AlertRule rule, ChannelStatus c) =>
        rule.Channels.Count == 0 || rule.Channels.Any(x => x == c.Id || (x.StartsWith("tag:", StringComparison.Ordinal) && c.Tags.Contains(x[4..])));

    private bool IsActive(AlertRule rule, DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, _time.LocalTimeZone);
        if (rule.ActiveDays.Count > 0 && !rule.ActiveDays.Any(d => AlertJson.ParseDay(d) == local.DayOfWeek)) return false;
        if (rule.ActiveHours is null || AlertJson.ParseHours(rule.ActiveHours) is not { } h) return true;
        var t = TimeOnly.FromDateTime(local.DateTime);
        return h.From <= h.To ? t >= h.From && t < h.To : t >= h.From || t < h.To;
    }

    private async Task<AlertHistoryEntry> DispatchAsync(AlertRule rule, AlertNotice notice, CancellationToken ct)
    {
        var deliveries = new List<AlertDelivery>();
        foreach (var action in rule.Actions)
        {
            var label = action switch
            {
                EmailAction e => $"e-mail {e.To}",
                WebhookAction w => $"webhook {new Uri(w.Url).Host}",
                ChannelAction c => $"channel {c.Channel}",
                _ => action.GetType().Name,
            };
            try
            {
                await SendAsync(action, notice, ct).ConfigureAwait(false);
                deliveries.Add(new AlertDelivery(label, true, null));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogWarning("Alert {Rule} via {Action} failed: {Error}", rule.Id, label, ex.Message);
                deliveries.Add(new AlertDelivery(label, false, ex.Message));
            }
        }
        var entry = new AlertHistoryEntry(notice, deliveries);
        _history.Enqueue(entry);
        while (_history.Count > HistorySize) _history.TryDequeue(out _);
        if (notice.ChannelId != "test")
        {
            await engine.Store.AddEventAsync(notice.Resolved ? "info" : "warn", notice.ChannelId,
                $"Alert {rule.DisplayName}: {notice.Subject}", ct).ConfigureAwait(false);
        }
        return entry;
    }

    private async Task SendAsync(AlertAction action, AlertNotice notice, CancellationToken ct)
    {
        switch (action)
        {
            case EmailAction e:
                if (Mail.Host is null) throw new InvalidOperationException("Switchboard:Smtp:Host is not set.");
                var server = new MailServer(Mail.Host, Mail.Port, Mail.Security, Mail.Username, Mail.Password);
                await Mailer.SendAsync(server, new MailMessage(Mail.From, Mailer.Addresses(e.To), [], "[Switchboard] " + notice.Subject,
                    notice.Text + $"\n\nRule: {notice.RuleName}\nTime: {notice.At.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}" +
                    (notice.MessageId is { } id ? $"\nMessage: {id}" : "")), ct).ConfigureAwait(false);
                break;
            case WebhookAction w:
                using (var request = new HttpRequestMessage(HttpMethod.Post, w.Url) { Content = System.Net.Http.Json.JsonContent.Create(notice, options: AlertJson.Compact) })
                {
                    foreach (var (name, value) in w.Headers) request.Headers.TryAddWithoutValidation(name, Template.ResolveEnvironment(value));
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
                }
                break;
            case ChannelAction c:
                var json = JsonSerializer.Serialize(notice, AlertJson.Compact);
                await engine.RouteAsync(c.Channel, json, new Dictionary<string, object?> { ["connector"] = "alert", ["alert"] = notice.RuleId }, ct).ConfigureAwait(false);
                break;
        }
    }
}
