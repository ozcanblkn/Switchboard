using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.Sqlite;

namespace Switchboard.Storage.Sqlite;

/// <summary>Number of rows whose content <see cref="SqliteMessageStore.ReencryptAsync"/> rewrote.</summary>
public sealed record ReencryptResult(long Messages, long Destinations);

// Encryption at rest. Callers never see ciphertext: content is sealed on the way in and opened on the way out, so
// IMessageStore is the same with or without a key. Only content columns are encrypted; status, timings, summary
// (message type), control id, error, filter reason and metadata stay plain because listing, search, statistics and
// alerts need them.
public sealed partial class SqliteMessageStore
{
    private static readonly (string Table, string[] Columns)[] ContentColumns =
    [
        ("messages", ["raw", "transformed", "response", "source_map", "channel_map", "log"]),
        ("destinations", ["encoded", "response", "channel_map"]),
    ];

    private readonly ContentCipher? _cipher;

    /// <summary>True when new content is encrypted, and so no longer added to the full-text index.</summary>
    public bool EncryptsContent => _cipher?.Encrypts == true;

    [return: NotNullIfNotNull(nameof(value))]
    private string? Seal(string? value) =>
        value is null ? null : _cipher is null ? ContentCipher.EscapePlain(value) : _cipher.Encrypt(value);

    [return: NotNullIfNotNull(nameof(value))]
    private string? Open(string? value)
    {
        if (value is null) return null;
        if (_cipher is not null) return _cipher.Decrypt(value);
        return ContentCipher.IsEncrypted(value)
            ? throw new ContentDecryptionException("Stored content is encrypted but no key is configured. Set Switchboard:Encryption:Key, or list the key under PreviousKeys.")
            : ContentCipher.UnescapePlain(value);
    }

    /// <summary>
    /// (Re)creates the triggers that keep the full-text index in step with the messages table. Ciphertext is never
    /// indexed: an encrypted column goes into the index as NULL. The delete side applies the same rule, because an
    /// external-content FTS5 table must be told exactly the values it indexed. Running this on every start upgrades
    /// older databases without a schema version bump, and a plain row keeps the entry it was indexed with.
    /// </summary>
    private static async Task InstallSearchTriggersAsync(SqliteConnection c, CancellationToken ct)
    {
        static string Plain(string column) => $"CASE WHEN substr({column}, 1, 5) = '{ContentCipher.Prefix}' THEN NULL ELSE {column} END";
        var newValues = $"new.id, {Plain("new.raw")}, {Plain("new.transformed")}";
        var oldValues = $"old.id, {Plain("old.raw")}, {Plain("old.transformed")}";
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            DROP TRIGGER IF EXISTS messages_ai;
            DROP TRIGGER IF EXISTS messages_ad;
            DROP TRIGGER IF EXISTS messages_au;
            CREATE TRIGGER messages_ai AFTER INSERT ON messages BEGIN
                INSERT INTO message_text (rowid, raw, transformed) VALUES ({newValues});
            END;
            CREATE TRIGGER messages_ad AFTER DELETE ON messages BEGIN
                INSERT INTO message_text (message_text, rowid, raw, transformed) VALUES ('delete', {oldValues});
            END;
            CREATE TRIGGER messages_au AFTER UPDATE OF raw, transformed ON messages BEGIN
                INSERT INTO message_text (message_text, rowid, raw, transformed) VALUES ('delete', {oldValues});
                INSERT INTO message_text (rowid, raw, transformed) VALUES ({newValues});
            END;
            """;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The WHERE condition for the search box. Content is matched through the full-text index; with keys
    /// configured the index misses encrypted rows, so the text also matches the control id exactly and the message
    /// type by prefix, which are stored in plain text.</summary>
    private string? TextCondition(SqliteCommand cmd, string? text, SearchContent within = SearchContent.Any)
    {
        if (FtsQuery(text) is not { } fts) return null;
        // an FTS5 column filter keeps the match to the received or the transformed content
        var column = within switch { SearchContent.Raw => "raw", SearchContent.Transformed => "transformed", _ => null };
        cmd.Parameters.AddWithValue("$text", column is null ? fts : $"{{{column}}} : ({fts})");
        const string content = "m.id IN (SELECT rowid FROM message_text WHERE message_text MATCH $text)";
        if (_cipher is null || column is not null) return content;
        var term = text!.Trim();
        cmd.Parameters.AddWithValue("$exact", term);
        cmd.Parameters.AddWithValue("$prefix", term.Replace(@"\", @"\\", StringComparison.Ordinal).Replace("%", @"\%", StringComparison.Ordinal).Replace("_", @"\_", StringComparison.Ordinal) + "%");
        return $@"({content} OR m.correlation_id = $exact OR m.summary LIKE $prefix ESCAPE '\')";
    }

    /// <summary>
    /// Rewrites stored content in the form the configured keys call for: plain rows are encrypted with the current key,
    /// rows sealed with a previous key are moved to the current one, and without a current key everything is decrypted
    /// (turning encryption off). Works in batches so the server can keep running, and can be interrupted and run again.
    /// </summary>
    public async Task<ReencryptResult> ReencryptAsync(CancellationToken ct)
    {
        if (_cipher is null) throw new InvalidOperationException("No encryption keys are configured: set Switchboard:Encryption:Key (and PreviousKeys for the keys being retired).");
        var counts = new long[ContentColumns.Length];
        for (var t = 0; t < ContentColumns.Length; t++)
        {
            var (table, columns) = ContentColumns[t];
            var after = 0L;
            while (true)
            {
                var (rewritten, last) = await WriteAsync(c => ReencryptBatchAsync(c, table, columns, after, ct), ct).ConfigureAwait(false);
                counts[t] += rewritten;
                if (last is null) break;
                after = last.Value;
            }
        }
        return new ReencryptResult(counts[0], counts[1]);
    }

    private async Task<(int Rewritten, long? Last)> ReencryptBatchAsync(SqliteConnection c, string table, string[] columns, long after, CancellationToken ct)
    {
        const int batch = 500;
        // read and update under one write transaction, so a concurrent delivery cannot slip in between
        await using var tx = c.BeginTransaction(deferred: false);
        var rows = new List<(long RowId, string?[] Values)>();
        await using (var select = c.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = $"SELECT rowid, {string.Join(", ", columns)} FROM {table} WHERE rowid > $after ORDER BY rowid LIMIT {batch};";
            select.Parameters.AddWithValue("$after", after);
            await using var r = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                rows.Add((r.GetInt64(0), [.. columns.Select((_, i) => r.IsDBNull(i + 1) ? null : r.GetString(i + 1))]));
        }
        var rewritten = 0;
        foreach (var (rowId, values) in rows)
        {
            var changes = columns.Select((name, i) => (name, value: values[i]))
                .Where(x => x.value is not null && _cipher!.NeedsRewrite(x.value))
                .ToList();
            if (changes.Count == 0) continue;
            await using var update = c.CreateCommand();
            update.Transaction = tx;
            update.CommandText = $"UPDATE {table} SET {string.Join(", ", changes.Select((x, i) => $"{x.name} = $v{i}"))} WHERE rowid = $id;";
            update.Parameters.AddWithValue("$id", rowId);
            foreach (var (x, i) in changes.Select((x, i) => (x, i)))
                update.Parameters.AddWithValue($"$v{i}", _cipher!.Encrypt(_cipher.Decrypt(x.value!)));
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            rewritten++;
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return (rewritten, rows.Count < batch ? null : rows[^1].RowId);
    }
}
