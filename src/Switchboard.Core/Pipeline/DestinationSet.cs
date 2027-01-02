using System.Collections;
using System.Globalization;

namespace Switchboard.Pipeline;

/// <summary>
/// The destinations a message still goes to. The source filter and transformer narrow it, in a script through
/// <c>destinationSet</c> or with a destinationSet step; a destination taken out is recorded as filtered with the reason,
/// without running its filter. Reprocessing to chosen destinations starts from a narrowed set.
/// </summary>
public sealed class DestinationSet
{
    private readonly IReadOnlyList<string> _all;
    private readonly HashSet<string> _removed = new(StringComparer.Ordinal);

    public DestinationSet(IEnumerable<string> names, IEnumerable<string>? only = null)
    {
        _all = [.. names];
        if (only is not null)
        {
            var keep = only.ToHashSet(StringComparer.Ordinal);
            foreach (var name in _all.Where(n => !keep.Contains(n))) _removed.Add(name);
            Preselected = true;
        }
    }

    /// <summary>The set was narrowed before the message was processed (a reprocess to chosen destinations).</summary>
    public bool Preselected { get; }

    public IReadOnlyCollection<string> All => _all;

    public bool Contains(string name) => _all.Contains(name, StringComparer.Ordinal) && !_removed.Contains(name);

    /// <returns>Whether any destination was taken out.</returns>
    public bool Remove(IEnumerable<string> names)
    {
        var changed = false;
        foreach (var name in names.Where(n => _all.Contains(n, StringComparer.Ordinal))) changed |= _removed.Add(name);
        return changed;
    }

    public bool RemoveAllExcept(IEnumerable<string> names)
    {
        var keep = names.ToHashSet(StringComparer.Ordinal);
        return Remove(_all.Where(n => !keep.Contains(n)));
    }

    public bool RemoveAll() => Remove(_all);

    /// <summary>
    /// Names from what a script passed: a name, a 1-based destination number (the metadata id Mirth scripts use), or
    /// an array of either. Unknown names are ignored, as Mirth ignores unknown ids.
    /// </summary>
    public IReadOnlyList<string> Resolve(object? value)
    {
        var result = new List<string>();
        void Add(object? v)
        {
            switch (v)
            {
                case null: break;
                case string s: result.Add(s); break;
                case double or int or long or decimal or float:
                    var index = Convert.ToInt32(v, CultureInfo.InvariantCulture);
                    if (index >= 1 && index <= _all.Count) result.Add(_all[index - 1]);
                    break;
                case IEnumerable list:
                    foreach (var item in list) Add(item);
                    break;
                default: result.Add(Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""); break;
            }
        }
        Add(value);
        return result;
    }
}

/// <summary>A reprocess request that cannot be carried out as asked.</summary>
public sealed class ReprocessException(string message) : Exception(message);
