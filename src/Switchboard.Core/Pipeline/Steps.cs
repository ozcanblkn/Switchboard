using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Switchboard.Channels;
using Switchboard.Scripting;

namespace Switchboard.Pipeline;

/// <summary>What a filter decided and why, kept with the message so "why was this filtered?" has an answer.</summary>
public sealed record FilterOutcome(bool Accepted, string? Reason)
{
    public static readonly FilterOutcome Pass = new(true, null);
}

/// <summary>Evaluates filters and runs transformer steps against a message.</summary>
public sealed class StepRunner(ScriptHost scripts, LookupTables lookups)
{
    private static readonly ConcurrentDictionary<string, Regex> Regexes = new();

    public FilterOutcome Evaluate(FilterDefinition? filter, MessageContext ctx, ScriptLog log)
    {
        if (filter is null || filter.Rules.Count == 0) return FilterOutcome.Pass;
        var failures = new List<string>();
        foreach (var (rule, i) in filter.Rules.Select((r, i) => (r, i)))
        {
            var passed = Evaluate(rule, ctx, log) != rule.Negate;
            var label = rule.Name ?? Describe(rule);
            if (filter.Mode == FilterMode.Any && passed) return FilterOutcome.Pass;
            if (filter.Mode == FilterMode.All && !passed) return new FilterOutcome(false, $"Rule {i + 1} failed: {label}");
            if (!passed) failures.Add(label);
        }
        return filter.Mode == FilterMode.All ? FilterOutcome.Pass : new FilterOutcome(false, "No rule matched: " + string.Join("; ", failures));
    }

    private bool Evaluate(FilterRule rule, MessageContext ctx, ScriptLog log)
    {
        if (rule.Op == FilterOperator.Script || rule.Script is not null)
            return scripts.EvaluateFilter(rule.Script ?? throw new InvalidOperationException("A script rule needs 'script'."), ctx, log);

        var field = rule.Field ?? throw new InvalidOperationException($"Filter rule '{rule.Name}' needs 'field'.");
        var actual = Read(field, ctx);
        var expected = rule.Value is null ? null : Template.Render(rule.Value, ctx);
        return rule.Op switch
        {
            FilterOperator.Equals => actual == expected,
            FilterOperator.NotEquals => actual != expected,
            FilterOperator.In => (rule.Values ?? []).Contains(actual),
            FilterOperator.NotIn => !(rule.Values ?? []).Contains(actual),
            FilterOperator.Contains => expected is not null && actual.Contains(expected, StringComparison.Ordinal),
            FilterOperator.StartsWith => expected is not null && actual.StartsWith(expected, StringComparison.Ordinal),
            FilterOperator.Matches => expected is not null && Regex(expected).IsMatch(actual),
            FilterOperator.Exists => actual.Length > 0,
            FilterOperator.NotExists => actual.Length == 0,
            _ => throw new InvalidOperationException($"Unknown operator {rule.Op}."),
        };
    }

    public void Transform(IReadOnlyList<TransformStep> steps, MessageContext ctx, ScriptLog log)
    {
        foreach (var (step, i) in steps.Select((s, i) => (s, i)))
        {
            if (!step.Enabled) continue;
            try
            {
                Apply(step, ctx, log);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new StepException($"Step {i + 1} ({step.Name ?? StepType(step)}): {ex.Message}", ex);
            }
        }
    }

    private void Apply(TransformStep step, MessageContext ctx, ScriptLog log)
    {
        var content = ctx.Content;
        switch (step)
        {
            case SetStep s:
                content.Set(s.Field, Template.Render(s.Value, ctx));
                break;
            case CopyStep c:
                content.Set(c.To, Read(c.From, ctx));
                break;
            case MapStep m:
                var code = content.Get(m.Field);
                string? mapped = null;
                if (m.Table is not null && m.Table.TryGetValue(code, out var v)) mapped = v;
                else if (m.Lookup is not null) mapped = lookups.Find(m.Lookup, code);
                mapped ??= m.Default;
                if (mapped is not null) content.Set(m.Target ?? m.Field, mapped);
                break;
            case ReplaceStep r:
                content.Set(r.Field, Regex(r.Pattern).Replace(content.Get(r.Field), r.Replacement));
                break;
            case RemoveSegmentStep rs:
                if (content is Hl7Content hl7) hl7.Message.RemoveSegments(rs.Segment);
                else throw new InvalidOperationException("removeSegment only applies to HL7 v2 messages.");
                break;
            case ToMapStep tm:
                ctx.Maps.Named(tm.Map)[tm.Key] = Read(tm.Field, ctx);
                break;
            case ScriptStep sc:
                scripts.Transform(sc.Code, ctx, log);
                break;
            case DestinationSetStep ds:
                var set = ctx.DestinationSet ?? throw new InvalidOperationException("destinationSet steps only work in the source transformer.");
                if (!Evaluate(ds.Filter, ctx, log).Accepted) break;
                _ = ds.Action switch
                {
                    DestinationSetAction.Remove => set.Remove(ds.Destinations),
                    DestinationSetAction.RemoveAllExcept => set.RemoveAllExcept(ds.Destinations),
                    _ => set.RemoveAll(),
                };
                break;
            default:
                throw new InvalidOperationException($"Unsupported step {step.GetType().Name}.");
        }
    }

    /// <summary>A field reference is a path in the message, or a template when it contains ${...}.</summary>
    private static string Read(string field, MessageContext ctx) =>
        field.Contains("${", StringComparison.Ordinal) ? Template.Render(field, ctx) : ctx.Content.Get(field);

    private static Regex Regex(string pattern) =>
        Regexes.GetOrAdd(pattern, p => new Regex(p, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)));

    public static string Describe(FilterRule r) => r.Op switch
    {
        FilterOperator.Script => "script",
        FilterOperator.In or FilterOperator.NotIn => $"{r.Field} {Op(r.Op)} [{string.Join(", ", r.Values ?? [])}]",
        FilterOperator.Exists or FilterOperator.NotExists => $"{r.Field} {Op(r.Op)}",
        _ => $"{r.Field} {Op(r.Op)} '{r.Value}'",
    } is var s && r.Negate ? "not " + s : s;

    private static string Op(FilterOperator op) => op switch
    {
        FilterOperator.Equals => "=",
        FilterOperator.NotEquals => "≠",
        FilterOperator.In => "in",
        FilterOperator.NotIn => "not in",
        FilterOperator.Contains => "contains",
        FilterOperator.StartsWith => "starts with",
        FilterOperator.Matches => "matches",
        FilterOperator.Exists => "exists",
        FilterOperator.NotExists => "is empty",
        _ => op.ToString(),
    };

    private static string StepType(TransformStep s) => s.GetType().Name.Replace("Step", "", StringComparison.Ordinal).ToLowerInvariant();
}

public sealed class StepException(string message, Exception inner) : Exception(message, inner);
