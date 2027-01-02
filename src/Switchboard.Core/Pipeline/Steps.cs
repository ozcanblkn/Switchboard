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
        return Evaluate(filter.Rules, filter.Mode, ctx, log, null);
    }

    /// <param name="indexes">The indexes bound by the forEach rules around these; null at the top.</param>
    private FilterOutcome Evaluate(IReadOnlyList<FilterRule> rules, FilterMode mode, MessageContext ctx, ScriptLog log, IReadOnlyDictionary<string, int>? indexes)
    {
        var failures = new List<string>();
        foreach (var (rule, i) in rules.Select((r, i) => (r, i)))
        {
            var (result, detail) = Evaluate(rule, ctx, log, indexes);
            var passed = result != rule.Negate;
            var label = rule.Name ?? Describe(rule);
            // the inner reason says which repeat failed; it means nothing when negation turned a pass into a failure
            if (!passed && detail is not null) label += ": " + detail;
            if (mode == FilterMode.Any && passed) return FilterOutcome.Pass;
            if (mode == FilterMode.All && !passed) return new FilterOutcome(false, $"Rule {i + 1} failed: {label}");
            if (!passed) failures.Add(label);
        }
        return mode == FilterMode.All ? FilterOutcome.Pass : new FilterOutcome(false, "No rule matched: " + string.Join("; ", failures));
    }

    private (bool Passed, string? Detail) Evaluate(FilterRule rule, MessageContext ctx, ScriptLog log, IReadOnlyDictionary<string, int>? indexes)
    {
        if (rule.Op == FilterOperator.ForEach) return EvaluateForEach(rule, ctx, log, indexes);
        if (rule.Op == FilterOperator.Script || rule.Script is not null)
            return (scripts.EvaluateFilter(rule.Script ?? throw new InvalidOperationException("A script rule needs 'script'."), ctx, log, indexes), null);

        var type = ctx.Content.DataType;
        var field = Iteration.BindPath(rule.Field ?? throw new InvalidOperationException($"Filter rule '{rule.Name}' needs 'field'."), indexes, type);
        var actual = Read(field, ctx);
        var expected = rule.Value is null ? null : Template.Render(Iteration.BindTemplate(rule.Value, indexes, type), ctx);
        var values = indexes is null ? rule.Values : rule.Values?.Select(v => Iteration.BindTemplate(v, indexes, type)).ToList();
        return (rule.Op switch
        {
            FilterOperator.Equals => actual == expected,
            FilterOperator.NotEquals => actual != expected,
            FilterOperator.In => (values ?? []).Contains(actual),
            FilterOperator.NotIn => !(values ?? []).Contains(actual),
            FilterOperator.Contains => expected is not null && actual.Contains(expected, StringComparison.Ordinal),
            FilterOperator.StartsWith => expected is not null && actual.StartsWith(expected, StringComparison.Ordinal),
            FilterOperator.Matches => expected is not null && Regex(expected).IsMatch(actual),
            FilterOperator.Exists => actual.Length > 0,
            FilterOperator.NotExists => actual.Length == 0,
            _ => throw new InvalidOperationException($"Unknown operator {rule.Op}."),
        }, null);
    }

    /// <summary>Checks the inner rules once per repeat. The reason names the repeat that decided the outcome, because
    /// "rule 1 failed" says little when the rule ran twelve times.</summary>
    private (bool Passed, string? Detail) EvaluateForEach(FilterRule rule, MessageContext ctx, ScriptLog log, IReadOnlyDictionary<string, int>? indexes)
    {
        var index = rule.Index ?? Iteration.DefaultIndex;
        var (path, first, count) = Repeats(rule.Field, index, ctx, indexes);
        var all = rule.Match == FilterMode.All;
        for (var k = first; k < first + count; k++)
        {
            var outcome = Evaluate(rule.Rules ?? [], rule.Mode ?? FilterMode.All, ctx, log, Iteration.With(indexes, index, k));
            if (!all && outcome.Accepted) return (true, null);
            if (all && !outcome.Accepted) return (false, $"{index}={k}: {Lower(outcome.Reason)}");
        }
        if (all) return (true, null);
        return (false, count == 0 ? $"{path} has no repeats" : $"no repeat matched ({count} checked)");
    }

    public void Transform(IReadOnlyList<TransformStep> steps, MessageContext ctx, ScriptLog log) => Transform(steps, ctx, log, null);

    private void Transform(IReadOnlyList<TransformStep> steps, MessageContext ctx, ScriptLog log, IReadOnlyDictionary<string, int>? indexes)
    {
        foreach (var (step, i) in steps.Select((s, i) => (s, i)))
        {
            if (!step.Enabled) continue;
            try
            {
                Apply(step, ctx, log, indexes);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new StepException($"Step {i + 1} ({step.Name ?? StepType(step)}): {ex.Message}", ex);
            }
        }
    }

    private void Apply(TransformStep step, MessageContext ctx, ScriptLog log, IReadOnlyDictionary<string, int>? indexes)
    {
        var content = ctx.Content;
        var type = content.DataType;
        string Path(string path) => Iteration.BindPath(path, indexes, type);
        switch (step)
        {
            case SetStep s:
                content.Set(Path(s.Field), Template.Render(Iteration.BindTemplate(s.Value, indexes, type), ctx));
                break;
            case CopyStep c:
                content.Set(Path(c.To), Read(Path(c.From), ctx));
                break;
            case MapStep m:
                var code = content.Get(Path(m.Field));
                string? mapped = null;
                if (m.Table is not null && m.Table.TryGetValue(code, out var v)) mapped = v;
                else if (m.Lookup is not null) mapped = lookups.Find(m.Lookup, code);
                mapped ??= m.Default is null ? null : Iteration.BindTemplate(m.Default, indexes, type);
                if (mapped is not null) content.Set(Path(m.Target ?? m.Field), mapped);
                break;
            case ReplaceStep r:
                // the pattern is a regular expression, where [i] is a character class: it is never bound
                var target = Path(r.Field);
                content.Set(target, Regex(r.Pattern).Replace(content.Get(target), r.Replacement));
                break;
            case RemoveSegmentStep rs:
                if (content is Hl7Content hl7) hl7.Message.RemoveSegments(rs.Segment);
                else throw new InvalidOperationException("removeSegment only applies to HL7 v2 messages.");
                break;
            case ToMapStep tm:
                ctx.Maps.Named(tm.Map)[Iteration.BindPath(tm.Key, indexes, type)] = Read(Path(tm.Field), ctx);
                break;
            case ScriptStep sc:
                scripts.Transform(sc.Code, ctx, log, indexes);
                break;
            case DestinationSetStep ds:
                var set = ctx.DestinationSet ?? throw new InvalidOperationException("destinationSet steps only work in the source transformer.");
                if (ds.Filter is { Rules.Count: > 0 } f && !Evaluate(f.Rules, f.Mode, ctx, log, indexes).Accepted) break;
                _ = ds.Action switch
                {
                    DestinationSetAction.Remove => set.Remove(ds.Destinations),
                    DestinationSetAction.RemoveAllExcept => set.RemoveAllExcept(ds.Destinations),
                    _ => set.RemoveAll(),
                };
                break;
            case ForEachStep fe:
                var index = fe.Index ?? Iteration.DefaultIndex;
                var (_, first, count) = Repeats(fe.Field, index, ctx, indexes);
                for (var k = first; k < first + count; k++)
                {
                    try
                    {
                        Transform(fe.Steps, ctx, log, Iteration.With(indexes, index, k));
                    }
                    catch (StepException ex)
                    {
                        throw new InvalidOperationException($"{index}={k}: {ex.Message}", ex);
                    }
                }
                break;
            default:
                throw new InvalidOperationException($"Unsupported step {step.GetType().Name}.");
        }
    }

    /// <summary>The iterated path with the outer indexes bound, the number of its first repeat and how many there are.</summary>
    private static (string Path, int First, int Count) Repeats(string? field, string index, MessageContext ctx, IReadOnlyDictionary<string, int>? indexes)
    {
        var content = ctx.Content;
        if (field is null) throw new InvalidOperationException("A forEach needs 'field', the repeating path.");
        var path = Iteration.BindPath(field, indexes, content.DataType);
        var pattern = Iteration.Pattern(path, index, content.DataType)
            ?? throw new InvalidOperationException($"forEach: '{field}' must hold the index [{index}] once, where the repeat is, e.g. OBX[{index}].");
        return (path, content.IndexBase, content.CountRepeats(pattern));
    }

    private static string Lower(string? reason) => string.IsNullOrEmpty(reason) ? "" : char.ToLowerInvariant(reason[0]) + reason[1..];

    /// <summary>A field reference is a path in the message, or a template when it contains ${...}.</summary>
    private static string Read(string field, MessageContext ctx) =>
        field.Contains("${", StringComparison.Ordinal) ? Template.Render(field, ctx) : ctx.Content.Get(field);

    private static Regex Regex(string pattern) =>
        Regexes.GetOrAdd(pattern, p => new Regex(p, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)));

    public static string Describe(FilterRule r) => r.Op switch
    {
        FilterOperator.Script => "script",
        FilterOperator.ForEach => $"for each {r.Field} ({(r.Match == FilterMode.All ? "all" : "any")})",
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
