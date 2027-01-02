using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Switchboard.Channels;

namespace Switchboard.Pipeline;

/// <summary>
/// Delimited text (CSV, tab- or pipe-separated). Paths address a record and a column, both from 1:
/// <c>row[2].name</c> (by the column's name), <c>row[2].3</c> (by position) and <c>row[2]</c> (the whole record).
/// <c>name</c> or <c>3</c> alone read the first record, which is what a message split into one record per message needs.
/// The header row is not a record. Untouched content serialises to exactly the text that came in.
/// </summary>
public sealed partial class DelimitedContent : MessageContent
{
    private readonly DelimitedFormat _format;
    private readonly string _original;
    private readonly bool _trailingSeparator;
    private readonly string _recordSeparatorOut;
    private bool _dirty;

    private DelimitedContent(DelimitedFormat format, string original, List<string>? header, List<List<string>> rows, bool trailingSeparator, string recordSeparatorOut)
    {
        _format = format;
        _original = original;
        Header = header;
        Rows = rows;
        _trailingSeparator = trailingSeparator;
        _recordSeparatorOut = recordSeparatorOut;
    }

    public override DataType DataType => DataType.Delimited;

    /// <summary>The header row as it was read, when the settings say there is one.</summary>
    public List<string>? Header { get; }

    public List<List<string>> Rows { get; }

    /// <summary>Names used to address columns: the configured names, else the header row, else none.</summary>
    public IReadOnlyList<string> ColumnNames => _format.Settings.ColumnNames.Count > 0 ? _format.Settings.ColumnNames : (IReadOnlyList<string>?)Header ?? [];

    public static DelimitedContent Parse(string text, DelimitedSettings? settings)
    {
        var format = new DelimitedFormat(settings ?? new DelimitedSettings());
        var records = format.Read(text);
        var crlf = format.Record == "\n" && text.Contains("\r\n", StringComparison.Ordinal);
        var trailing = text.EndsWith(format.Record, StringComparison.Ordinal);
        var fields = records.Select(r => r.Fields).ToList();
        List<string>? header = null;
        if (format.Settings.Header && fields.Count > 0)
        {
            header = fields[0];
            fields.RemoveAt(0);
        }
        return new DelimitedContent(format, text, header, fields, trailing, crlf ? "\r\n" : format.Record);
    }

    public override string Get(string path)
    {
        var (row, column) = Resolve(path, forWrite: false);
        if (row < 0 || row >= Rows.Count) return "";
        if (column is null) return _format.WriteRecord(Rows[row]);
        return column.Value < Rows[row].Count ? Rows[row][column.Value] : "";
    }

    public override void Set(string path, string? value)
    {
        var (row, column) = Resolve(path, forWrite: true);
        while (Rows.Count <= row) Rows.Add([]);
        if (column is null)
        {
            Rows[row] = value is null ? [] : _format.Read(value).FirstOrDefault()?.Fields ?? [];
        }
        else
        {
            var record = Rows[row];
            while (record.Count <= column.Value) record.Add("");
            record[column.Value] = value ?? "";
        }
        _dirty = true;
    }

    /// <summary>Only records repeat: <c>row[*]</c> counts them.</summary>
    public override int CountRepeats(string pattern) =>
        pattern.Trim().StartsWith("row[*]", StringComparison.Ordinal) ? Rows.Count : throw new FormatException($"'{pattern}': put the index on the record, e.g. row[i].name.");

    public override MessageContent Clone()
    {
        var copy = new DelimitedContent(_format, _original, Header is null ? null : [.. Header], [.. Rows.Select(r => new List<string>(r))], _trailingSeparator, _recordSeparatorOut);
        copy._dirty = _dirty;
        return copy;
    }

    public override string Serialize()
    {
        if (!_dirty) return _original;
        var records = (Header is null ? Rows : Rows.Prepend(Header)).Select(_format.WriteRecord);
        var text = string.Join(_recordSeparatorOut, records);
        return _trailingSeparator ? text + _recordSeparatorOut : text;
    }

    /// <summary>The records as a JSON array: objects keyed by column name when there are names, arrays otherwise.</summary>
    public JsonArray ToJson()
    {
        var names = ColumnNames;
        var array = new JsonArray();
        foreach (var row in Rows)
        {
            if (names.Count == 0)
            {
                array.Add(new JsonArray([.. row.Select(v => (JsonNode?)JsonValue.Create(v))]));
                continue;
            }
            var obj = new JsonObject();
            for (var i = 0; i < Math.Max(names.Count, row.Count); i++)
            {
                var key = i < names.Count && names[i].Length > 0 ? names[i] : $"column{i + 1}";
                obj[key] = i < row.Count ? row[i] : "";
            }
            array.Add(obj);
        }
        return array;
    }

    public static bool IsPath(string path) => PathRegex().IsMatch(path.Trim());

    /// <summary>Row index from 0, and column index from 0 or null for the whole record.</summary>
    private (int Row, int? Column) Resolve(string path, bool forWrite)
    {
        var m = PathRegex().Match(path.Trim());
        if (!m.Success) throw new FormatException($"'{path}' is not a delimited path. Expected forms like row[2].name, row[2].3 or name.");
        var row = m.Groups["row"].Success ? int.Parse(m.Groups["row"].Value, CultureInfo.InvariantCulture) : 1;
        if (row < 1) throw new FormatException($"'{path}': rows are numbered from 1.");
        var col = m.Groups["col"];
        if (!col.Success) return (row - 1, null);
        if (int.TryParse(col.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
        {
            if (index < 1) throw new FormatException($"'{path}': columns are numbered from 1.");
            return (row - 1, index - 1);
        }
        var names = ColumnNames;
        for (var i = 0; i < names.Count; i++)
            if (string.Equals(names[i], col.Value, StringComparison.Ordinal)) return (row - 1, i);
        if (forWrite) throw new InvalidOperationException($"There is no column named '{col.Value}'. Name the columns with a header row or columnNames, or address it by number.");
        return (-1, null);
    }

    // row[2].name, row[2].3, row[2], row.name, name, 3
    [GeneratedRegex(@"^(?:row(?:\[(?<row>\d+)\])?(?:\.(?<col>[^.\[\]]+))?|(?<col>[^.\[\]]+))$")]
    private static partial Regex PathRegex();
}

/// <summary>Reads and writes records for one set of <see cref="DelimitedSettings"/>.</summary>
internal sealed class DelimitedFormat
{
    public DelimitedFormat(DelimitedSettings settings)
    {
        Settings = settings;
        Column = Unescape(settings.ColumnSeparator);
        Record = Unescape(settings.RecordSeparator);
        Quote = Unescape(settings.Quote);
        if (Column.Length == 0 || Record.Length == 0) throw new FormatException("Delimited content needs a column separator and a record separator.");
    }

    public DelimitedSettings Settings { get; }
    public string Column { get; }
    public string Record { get; }
    public string Quote { get; }

    /// <summary>Tab, line feed and carriage return can be written as \t, \n and \r, the way a form field or a Mirth export holds them.</summary>
    public static string Unescape(string value) =>
        value.Replace("\\t", "\t", StringComparison.Ordinal).Replace("\\r", "\r", StringComparison.Ordinal).Replace("\\n", "\n", StringComparison.Ordinal);

    public sealed record ParsedRecord(List<string> Fields, int Start, int End);

    /// <summary>Splits text into records. Empty lines are skipped; a quote that is never closed is an error, since the
    /// rest of the payload would silently become one value.</summary>
    public List<ParsedRecord> Read(string text)
    {
        var records = new List<ParsedRecord>();
        var fields = new List<string>();
        var value = new StringBuilder();
        var quoted = false;
        var inQuotes = false;
        var start = 0;
        var i = 0;

        void EndField()
        {
            fields.Add(value.ToString());
            value.Clear();
            quoted = false;
        }

        void EndRecord(int end)
        {
            EndField();
            if (!(fields.Count == 1 && fields[0].Length == 0 && end == start)) records.Add(new ParsedRecord(fields, start, end));
            fields = [];
        }

        while (i < text.Length)
        {
            if (inQuotes)
            {
                if (string.CompareOrdinal(text, i, Quote, 0, Quote.Length) == 0)
                {
                    if (string.CompareOrdinal(text, i + Quote.Length, Quote, 0, Quote.Length) == 0)
                    {
                        value.Append(Quote);
                        i += Quote.Length * 2;
                    }
                    else
                    {
                        inQuotes = false;
                        i += Quote.Length;
                    }
                }
                else
                {
                    value.Append(text[i++]);
                }
                continue;
            }
            if (Quote.Length > 0 && value.Length == 0 && !quoted && string.CompareOrdinal(text, i, Quote, 0, Quote.Length) == 0)
            {
                inQuotes = quoted = true;
                i += Quote.Length;
            }
            else if (string.CompareOrdinal(text, i, Column, 0, Column.Length) == 0)
            {
                EndField();
                i += Column.Length;
            }
            else if (Record == "\n" && text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                EndRecord(i);
                i += 2;
                start = i;
            }
            else if (string.CompareOrdinal(text, i, Record, 0, Record.Length) == 0)
            {
                EndRecord(i);
                i += Record.Length;
                start = i;
            }
            else
            {
                value.Append(text[i++]);
            }
        }
        if (inQuotes) throw new FormatException($"Record {records.Count + 1} has a quoted value that is never closed.");
        if (fields.Count > 0 || value.Length > 0 || quoted) EndRecord(text.Length);
        return records;
    }

    public string WriteRecord(IEnumerable<string> fields) => string.Join(Column, fields.Select(WriteField));

    private string WriteField(string value)
    {
        if (Quote.Length == 0) return value;
        var needsQuotes = value.Contains(Column, StringComparison.Ordinal) || value.Contains(Record, StringComparison.Ordinal)
            || value.Contains(Quote, StringComparison.Ordinal) || value.Contains('\r') || value.Contains('\n');
        return needsQuotes ? Quote + value.Replace(Quote, Quote + Quote, StringComparison.Ordinal) + Quote : value;
    }
}
