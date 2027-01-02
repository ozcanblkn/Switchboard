using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard.Scripting;

namespace Switchboard.Storage.Sqlite;

/// <summary>
/// SQLite message store (WAL mode). One writer at a time, serialised in-process so writers queue on a semaphore
/// instead of spinning on SQLITE_BUSY; readers run concurrently. Content is full-text indexed with FTS5, so the
/// message browser can find a patient name or an MRN across millions of messages. Given a <see cref="ContentCipher"/>,
/// the content columns are encrypted at rest instead (see SqliteMessageStore.Encryption.cs).
/// </summary>
public sealed partial class SqliteMessageStore : IMessageStore, IDisposable
{
    private const int SchemaVersion = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _connectionString;
    private readonly SemaphoreSlim _write = new(1, 1);

    public SqliteMessageStore(string path, ContentCipher? cipher = null)
    {
        _cipher = cipher;
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (dir is not null) Directory.CreateDirectory(dir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            DefaultTimeout = 30,
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken ct)
    {
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await MigrateAsync(c, ct).ConfigureAwait(false);
        await InstallSearchTriggersAsync(c, ct).ConfigureAwait(false);
        // Statistics baselines: a reset records the last message id at the time, and current counts cover the messages
        // after it. destination '' is the whole channel. Created on every start, so existing stores gain it too.
        await ExecAsync(c, """
            CREATE TABLE IF NOT EXISTS statistics_resets (
                channel_id  TEXT    NOT NULL,
                destination TEXT    NOT NULL,
                after_id    INTEGER NOT NULL,
                reset_at    INTEGER NOT NULL,
                PRIMARY KEY (channel_id, destination)
            );
            """, ct).ConfigureAwait(false);
    }

    private static async Task MigrateAsync(SqliteConnection c, CancellationToken ct)
    {
        await ExecAsync(c, "PRAGMA journal_mode = WAL;", ct).ConfigureAwait(false);
        var version = Convert.ToInt32(await ScalarAsync(c, "PRAGMA user_version;", ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        if (version >= SchemaVersion) return;
        if (version is 1 or 2)
        {
            // 1 -> 2: custom metadata columns
            if (version == 1) await ExecAsync(c, "ALTER TABLE messages ADD COLUMN metadata TEXT;", ct).ConfigureAwait(false);
            // 2 -> 3: destinations waiting for the one before them in a chain
            var hasWaiting = Convert.ToInt64(await ScalarAsync(c, "SELECT COUNT(*) FROM pragma_table_info('destinations') WHERE name = 'waiting';", ct).ConfigureAwait(false), CultureInfo.InvariantCulture) > 0;
            if (!hasWaiting) await ExecAsync(c, "ALTER TABLE destinations ADD COLUMN waiting INTEGER NOT NULL DEFAULT 0;", ct).ConfigureAwait(false);
            await ExecAsync(c, $"PRAGMA user_version = {SchemaVersion};", ct).ConfigureAwait(false);
            return;
        }
        await ExecAsync(c, """
            CREATE TABLE IF NOT EXISTS messages (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                channel_id      TEXT    NOT NULL,
                received_at     INTEGER NOT NULL,
                status          TEXT    NOT NULL,
                source_status   TEXT    NOT NULL,
                summary         TEXT,
                correlation_id  TEXT,
                raw             TEXT,
                transformed     TEXT,
                response        TEXT,
                error           TEXT,
                filter_reason   TEXT,
                source_map      TEXT,
                channel_map     TEXT,
                log             TEXT,
                processing_ms   REAL    NOT NULL DEFAULT 0,
                metadata        TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_messages_channel ON messages (channel_id, id DESC);
            CREATE INDEX IF NOT EXISTS ix_messages_status ON messages (channel_id, status);
            CREATE INDEX IF NOT EXISTS ix_messages_correlation ON messages (correlation_id) WHERE correlation_id IS NOT NULL;
            CREATE INDEX IF NOT EXISTS ix_messages_received ON messages (received_at);

            CREATE TABLE IF NOT EXISTS destinations (
                message_id      INTEGER NOT NULL REFERENCES messages (id) ON DELETE CASCADE,
                idx             INTEGER NOT NULL,
                channel_id      TEXT    NOT NULL,
                name            TEXT    NOT NULL,
                status          TEXT    NOT NULL,
                encoded         TEXT,
                response        TEXT,
                error           TEXT,
                filter_reason   TEXT,
                attempts        INTEGER NOT NULL DEFAULT 0,
                next_attempt_at INTEGER,
                sent_at         INTEGER,
                updated_at      INTEGER NOT NULL,
                channel_map     TEXT,
                waiting         INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (message_id, idx)
            );
            CREATE INDEX IF NOT EXISTS ix_destinations_queue ON destinations (channel_id, name, message_id) WHERE status = 'Queued';
            CREATE INDEX IF NOT EXISTS ix_destinations_status ON destinations (channel_id, name, status);
            CREATE INDEX IF NOT EXISTS ix_destinations_errors ON destinations (updated_at) WHERE status = 'Error';

            CREATE VIRTUAL TABLE IF NOT EXISTS message_text USING fts5 (
                raw, transformed, content = 'messages', content_rowid = 'id', tokenize = 'unicode61 remove_diacritics 2'
            );

            CREATE TABLE IF NOT EXISTS events (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                at          INTEGER NOT NULL,
                level       TEXT    NOT NULL,
                channel_id  TEXT,
                text        TEXT    NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_events_channel ON events (channel_id, id DESC);
            """, ct).ConfigureAwait(false);
        await ExecAsync(c, $"PRAGMA user_version = {SchemaVersion};", ct).ConfigureAwait(false);
    }

    public Task<long> InsertAsync(NewMessage m, CancellationToken ct) => WriteAsync(async c =>
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO messages (channel_id, received_at, status, source_status, raw, source_map)
            VALUES ($channel, $at, 'Received', 'Received', $raw, $map)
            RETURNING id;
            """;
        cmd.Parameters.AddWithValue("$channel", m.ChannelId);
        cmd.Parameters.AddWithValue("$at", m.ReceivedAt.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$raw", m.StoreContent ? Seal(m.Raw) : DBNull.Value);
        cmd.Parameters.AddWithValue("$map", Seal(ToJson(m.SourceMap)));
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }, ct);

    public async Task<IReadOnlyList<PendingMessage>> UnprocessedAsync(string channelId, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, received_at, raw, source_map FROM messages WHERE channel_id = $c AND source_status = 'Received' AND raw IS NOT NULL ORDER BY id;";
        cmd.Parameters.AddWithValue("$c", channelId);
        var list = new List<PendingMessage>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            list.Add(new PendingMessage(r.GetInt64(0), FromMs(r.GetInt64(1)), Open(r.GetString(2)), FromJson(Open(Str(r, 3)))));
        return list;
    }

    public Task CompleteSourceAsync(long id, SourceResult s, bool storeContent, CancellationToken ct) => WriteAsync(async c =>
    {
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE messages SET source_status = $status, summary = $summary, correlation_id = $corr, transformed = $transformed,
                    response = $response, error = $error, filter_reason = $filter, channel_map = $cmap, log = $log, processing_ms = $ms,
                    metadata = $meta
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$status", s.Status.ToString());
            cmd.Parameters.AddWithValue("$summary", (object?)s.Summary ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$corr", (object?)s.CorrelationId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$transformed", storeContent ? (object?)Seal(s.Transformed) ?? DBNull.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$response", storeContent ? (object?)Seal(s.Response) ?? DBNull.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$error", (object?)s.Error ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$filter", (object?)s.FilterReason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cmap", s.ChannelMap is null ? DBNull.Value : Seal(ToJson(s.ChannelMap)));
            cmd.Parameters.AddWithValue("$log", s.Log is null || s.Log.Count == 0 ? DBNull.Value : Seal(JsonSerializer.Serialize(s.Log, Json)));
            cmd.Parameters.AddWithValue("$ms", s.ProcessingMs);
            cmd.Parameters.AddWithValue("$meta", s.Metadata is null || s.Metadata.Count == 0 ? DBNull.Value : JsonSerializer.Serialize(s.Metadata, Json));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        if (!storeContent)
        {
            await using var clear = c.CreateCommand();
            clear.Transaction = tx;
            clear.CommandText = "UPDATE messages SET raw = NULL WHERE id = $id AND raw IS NOT NULL;";
            clear.Parameters.AddWithValue("$id", id);
            await clear.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await RecomputeStatusAsync(c, tx, id, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return 0;
    }, ct);

    public Task ResetForReprocessAsync(long id, IReadOnlyDictionary<string, object?> sourceMap, IReadOnlyCollection<int>? destinationIndexes, CancellationToken ct) => WriteAsync(async c =>
    {
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE messages SET status = 'Received', source_status = 'Received', transformed = NULL, response = NULL, error = NULL,
                    filter_reason = NULL, channel_map = NULL, log = NULL, processing_ms = 0, metadata = NULL, source_map = $map
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$map", Seal(ToJson(sourceMap)));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await using (var delete = c.CreateCommand())
        {
            delete.Transaction = tx;
            delete.CommandText = destinationIndexes is null
                ? "DELETE FROM destinations WHERE message_id = $id;"
                : $"DELETE FROM destinations WHERE message_id = $id AND idx IN ({string.Join(',', destinationIndexes.Select(i => i.ToString(CultureInfo.InvariantCulture)))});";
            delete.Parameters.AddWithValue("$id", id);
            if (destinationIndexes is not { Count: 0 }) await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return 0;
    }, ct);

    public Task<IReadOnlyList<long>> DeleteAsync(IReadOnlyCollection<long> ids, CancellationToken ct) => WriteAsync<IReadOnlyList<long>>(async c =>
    {
        var deleted = new List<long>();
        foreach (var chunk in ids.Distinct().Chunk(500))
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"""
                DELETE FROM messages WHERE id IN ({string.Join(',', chunk)}) AND source_status <> 'Received'
                  AND NOT EXISTS (SELECT 1 FROM destinations d WHERE d.message_id = messages.id AND d.status = 'Queued')
                RETURNING id;
                """;
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) deleted.Add(r.GetInt64(0));
        }
        return deleted;
    }, ct);

    public Task SaveDestinationAsync(DestinationRecord d, bool storeContent, CancellationToken ct) => WriteAsync(async c =>
    {
        // queued content must be kept whatever the storage policy says: it is what will be sent
        var keep = storeContent || d.Status == MessageStatus.Queued;
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO destinations (message_id, idx, channel_id, name, status, encoded, response, error, filter_reason, attempts,
                                          next_attempt_at, sent_at, updated_at, channel_map, waiting)
                VALUES ($m, $i, $c, $n, $s, $enc, $resp, $err, $filter, $att, $next, $sent, $upd, $cmap, $wait)
                ON CONFLICT (message_id, idx) DO UPDATE SET
                    status = excluded.status, encoded = excluded.encoded, response = excluded.response, error = excluded.error,
                    filter_reason = excluded.filter_reason, attempts = excluded.attempts, next_attempt_at = excluded.next_attempt_at,
                    sent_at = excluded.sent_at, updated_at = excluded.updated_at, channel_map = excluded.channel_map, waiting = excluded.waiting;
                """;
            cmd.Parameters.AddWithValue("$m", d.MessageId);
            cmd.Parameters.AddWithValue("$i", d.Index);
            cmd.Parameters.AddWithValue("$c", d.ChannelId);
            cmd.Parameters.AddWithValue("$n", d.Name);
            cmd.Parameters.AddWithValue("$s", d.Status.ToString());
            cmd.Parameters.AddWithValue("$enc", keep ? (object?)Seal(d.Encoded) ?? DBNull.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$resp", keep ? (object?)Seal(d.Response) ?? DBNull.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$err", (object?)d.Error ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$filter", (object?)d.FilterReason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$att", d.Attempts);
            cmd.Parameters.AddWithValue("$next", d.NextAttemptAt is { } n ? n.ToUnixTimeMilliseconds() : DBNull.Value);
            cmd.Parameters.AddWithValue("$sent", d.SentAt is { } s ? s.ToUnixTimeMilliseconds() : DBNull.Value);
            cmd.Parameters.AddWithValue("$upd", d.UpdatedAt.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$cmap", d.Status == MessageStatus.Queued && d.ChannelMap is not null ? Seal(ToJson(d.ChannelMap)) : DBNull.Value);
            cmd.Parameters.AddWithValue("$wait", d.Status == MessageStatus.Queued && d.WaitingForPrevious ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await RecomputeStatusAsync(c, tx, d.MessageId, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return 0;
    }, ct);

    /// <summary>A message's status summarises its source and destinations: any error wins, then anything queued.</summary>
    private static async Task RecomputeStatusAsync(SqliteConnection c, SqliteTransaction tx, long id, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE messages SET status = CASE
                WHEN source_status IN ('Error', 'Filtered', 'Received') THEN source_status
                WHEN EXISTS (SELECT 1 FROM destinations WHERE message_id = $id AND status = 'Error') THEN 'Error'
                WHEN EXISTS (SELECT 1 FROM destinations WHERE message_id = $id AND status = 'Queued') THEN 'Queued'
                WHEN EXISTS (SELECT 1 FROM destinations WHERE message_id = $id AND status = 'Sent') THEN 'Sent'
                WHEN EXISTS (SELECT 1 FROM destinations WHERE message_id = $id) THEN 'Filtered'
                ELSE source_status END
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<DestinationRecord?> NextQueuedAsync(string channelId, string destination, bool rotate, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {DestinationColumns} FROM destinations WHERE channel_id = $c AND name = $n AND status = 'Queued' ORDER BY {(rotate ? "COALESCE(next_attempt_at, 0), message_id" : "message_id")} LIMIT 1;";
        cmd.Parameters.AddWithValue("$c", channelId);
        cmd.Parameters.AddWithValue("$n", destination);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? ReadDestination(r) : null;
    }

    public async Task<int> QueueDepthAsync(string channelId, string destination, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM destinations WHERE channel_id = $c AND name = $n AND status = 'Queued';";
        cmd.Parameters.AddWithValue("$c", channelId);
        cmd.Parameters.AddWithValue("$n", destination);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    public Task<int> ClearQueueAsync(string channelId, string destination, string reason, CancellationToken ct) => WriteAsync(async c =>
    {
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        var ids = new List<long>();
        await using (var select = c.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = "SELECT message_id FROM destinations WHERE channel_id = $c AND name = $n AND status = 'Queued';";
            select.Parameters.AddWithValue("$c", channelId);
            select.Parameters.AddWithValue("$n", destination);
            await using var r = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) ids.Add(r.GetInt64(0));
        }
        await using (var update = c.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = "UPDATE destinations SET status = 'Error', error = $reason, next_attempt_at = NULL, updated_at = $now WHERE channel_id = $c AND name = $n AND status = 'Queued';";
            update.Parameters.AddWithValue("$c", channelId);
            update.Parameters.AddWithValue("$n", destination);
            update.Parameters.AddWithValue("$reason", reason);
            update.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        foreach (var id in ids) await RecomputeStatusAsync(c, tx, id, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return ids.Count;
    }, ct);

    public async Task<MessagePage> SearchAsync(MessageQuery q, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = c.CreateCommand();
        var where = new List<string>();
        if (q.ChannelId is not null) { where.Add("m.channel_id = $channel"); cmd.Parameters.AddWithValue("$channel", q.ChannelId); }
        if (q.Status is not null) { where.Add("m.status = $status"); cmd.Parameters.AddWithValue("$status", q.Status.Value.ToString()); }
        if (q.CorrelationId is not null) { where.Add("m.correlation_id = $corr"); cmd.Parameters.AddWithValue("$corr", q.CorrelationId); }
        if (q.From is not null) { where.Add("m.received_at >= $from"); cmd.Parameters.AddWithValue("$from", q.From.Value.ToUnixTimeMilliseconds()); }
        if (q.To is not null) { where.Add("m.received_at < $to"); cmd.Parameters.AddWithValue("$to", q.To.Value.ToUnixTimeMilliseconds()); }
        if (q.Before is not null) { where.Add("m.id < $before"); cmd.Parameters.AddWithValue("$before", q.Before.Value); }
        foreach (var (i, (name, value)) in (q.Metadata ?? new Dictionary<string, string>()).Index())
        {
            where.Add($"json_extract(m.metadata, $mp{i}) = $mv{i}");
            cmd.Parameters.AddWithValue($"$mp{i}", "$.\"" + name.Replace("\"", "", StringComparison.Ordinal) + "\"");
            cmd.Parameters.AddWithValue($"$mv{i}", value);
        }
        if (q.ContentType == SearchContent.Response)
        {
            if (Like(q.Text) is { } pattern)
            {
                where.Add(@"(m.response LIKE $resp ESCAPE '\' OR EXISTS (SELECT 1 FROM destinations d WHERE d.message_id = m.id AND d.response LIKE $resp ESCAPE '\'))");
                cmd.Parameters.AddWithValue("$resp", pattern);
            }
        }
        else if (TextCondition(cmd, q.Text, q.ContentType) is { } text) where.Add(text);
        if (Like(q.Error) is { } error)
        {
            where.Add(@"(m.error LIKE $err ESCAPE '\' OR EXISTS (SELECT 1 FROM destinations d WHERE d.message_id = m.id AND d.error LIKE $err ESCAPE '\'))");
            cmd.Parameters.AddWithValue("$err", error);
        }
        if (q.Destination is not null || q.DestinationStatus is not null)
        {
            var conditions = new List<string>();
            if (q.Destination is not null) { conditions.Add("d.name = $dname"); cmd.Parameters.AddWithValue("$dname", q.Destination); }
            if (q.DestinationStatus is not null) { conditions.Add("d.status = $dstatus"); cmd.Parameters.AddWithValue("$dstatus", q.DestinationStatus.Value.ToString()); }
            where.Add($"EXISTS (SELECT 1 FROM destinations d WHERE d.message_id = m.id AND {string.Join(" AND ", conditions)})");
        }
        if (q.MinSize is not null) { where.Add("length(m.raw) >= $minsize"); cmd.Parameters.AddWithValue("$minsize", q.MinSize.Value); }
        if (q.MaxSize is not null) { where.Add("length(m.raw) <= $maxsize"); cmd.Parameters.AddWithValue("$maxsize", q.MaxSize.Value); }
        var limit = Math.Clamp(q.Limit, 1, 500);
        cmd.CommandText = $"""
            SELECT m.id, m.channel_id, m.received_at, m.status, m.summary, m.correlation_id, m.error, m.processing_ms, m.metadata
            FROM messages m {(where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "")}
            ORDER BY m.id DESC LIMIT {limit + 1};
            """;
        var rows = new List<(long Id, string Channel, long At, string Status, string? Summary, string? Corr, string? Error, double Ms, string? Meta)>();
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                rows.Add((r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetString(3), Str(r, 4), Str(r, 5), Str(r, 6), r.GetDouble(7), Str(r, 8)));
        }
        var more = rows.Count > limit;
        if (more) rows.RemoveAt(rows.Count - 1);
        var destinations = await DestinationSummariesAsync(c, rows.Select(r => r.Id).ToList(), ct).ConfigureAwait(false);
        var items = rows.Select(r => new MessageSummary(r.Id, r.Channel, FromMs(r.At), Enum.Parse<MessageStatus>(r.Status), r.Summary, r.Corr, r.Error, r.Ms,
            destinations.GetValueOrDefault(r.Id) ?? [], Metadata(r.Meta))).ToList();
        return new MessagePage(items, more ? items[^1].Id : null);
    }

    private static async Task<Dictionary<long, List<DestinationSummary>>> DestinationSummariesAsync(SqliteConnection c, List<long> ids, CancellationToken ct)
    {
        var result = new Dictionary<long, List<DestinationSummary>>();
        if (ids.Count == 0) return result;
        await using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT message_id, name, status, attempts FROM destinations WHERE message_id IN ({string.Join(',', ids)}) ORDER BY message_id, idx;";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = r.GetInt64(0);
            if (!result.TryGetValue(id, out var list)) result[id] = list = [];
            list.Add(new DestinationSummary(r.GetString(1), Enum.Parse<MessageStatus>(r.GetString(2)), r.GetInt32(3)));
        }
        return result;
    }

    public async Task<MessageDetail?> GetAsync(long id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id, channel_id, received_at, status, summary, correlation_id, error, processing_ms,
                   raw, transformed, response, filter_reason, source_map, channel_map, log, metadata
            FROM messages WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        MessageSummary summary;
        string? raw, transformed, response, filter, sourceMap, channelMap, log;
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) return null;
            summary = new MessageSummary(r.GetInt64(0), r.GetString(1), FromMs(r.GetInt64(2)), Enum.Parse<MessageStatus>(r.GetString(3)),
                Str(r, 4), Str(r, 5), Str(r, 6), r.GetDouble(7), [], Metadata(Str(r, 15)));
            (raw, transformed, response, filter, sourceMap, channelMap, log) = (Open(Str(r, 8)), Open(Str(r, 9)), Open(Str(r, 10)), Str(r, 11), Open(Str(r, 12)), Open(Str(r, 13)), Open(Str(r, 14)));
        }
        var destinations = new List<DestinationRecord>();
        await using (var d = c.CreateCommand())
        {
            d.CommandText = $"SELECT {DestinationColumns} FROM destinations WHERE message_id = $id ORDER BY idx;";
            d.Parameters.AddWithValue("$id", id);
            await using var r = await d.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) destinations.Add(ReadDestination(r));
        }
        summary = summary with { Destinations = [.. destinations.Select(x => new DestinationSummary(x.Name, x.Status, x.Attempts))] };
        var entries = log is null ? [] : JsonSerializer.Deserialize<List<ScriptLogEntry>>(log, Json) ?? [];
        return new MessageDetail(summary, raw, transformed, response, filter, FromJson(sourceMap), FromJson(channelMap), entries, destinations);
    }

    public async Task<IReadOnlyDictionary<string, ChannelStatistics>> StatisticsAsync(CancellationToken ct)
    {
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        var stats = new Dictionary<string, ChannelStatistics>(StringComparer.Ordinal);
        await using (var cmd = c.CreateCommand())
        {
            // one pass gives both: the lifetime totals and the counts after the channel's reset baseline (0 when none)
            cmd.CommandText = """
                SELECT m.channel_id, COUNT(*), SUM(m.status = 'Filtered'), SUM(m.status = 'Sent'), SUM(m.status = 'Error'), MAX(m.received_at),
                       SUM(m.id > COALESCE(b.after_id, 0)),
                       SUM(m.id > COALESCE(b.after_id, 0) AND m.status = 'Filtered'),
                       SUM(m.id > COALESCE(b.after_id, 0) AND m.status = 'Sent'),
                       SUM(m.id > COALESCE(b.after_id, 0) AND m.status = 'Error'),
                       MAX(b.reset_at)
                FROM messages m LEFT JOIN statistics_resets b ON b.channel_id = m.channel_id AND b.destination = ''
                GROUP BY m.channel_id;
                """;
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                stats[r.GetString(0)] = new ChannelStatistics(r.GetInt64(6), r.GetInt64(7), r.GetInt64(8), 0, r.GetInt64(9), FromMs(r.GetInt64(5)))
                {
                    ResetAt = r.IsDBNull(10) ? null : FromMs(r.GetInt64(10)),
                    Lifetime = new StatisticsTotals(r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4)),
                };
        }
        await using (var cmd = c.CreateCommand())
        {
            // a channel reset before it stored anything still shows when counting started
            cmd.CommandText = "SELECT channel_id, reset_at FROM statistics_resets WHERE destination = '';";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                stats.TryAdd(r.GetString(0), new ChannelStatistics(0, 0, 0, 0, 0, null) { ResetAt = FromMs(r.GetInt64(1)) });
        }
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT channel_id, COUNT(*) FROM destinations WHERE status = 'Queued' GROUP BY channel_id;";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                if (stats.TryGetValue(r.GetString(0), out var s)) stats[r.GetString(0)] = s with { Queued = r.GetInt64(1) };
        }
        return stats;
    }

    public async Task<IReadOnlyDictionary<string, DestinationStatistics>> DestinationStatisticsAsync(string channelId, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = c.CreateCommand();
        // A destination's own baseline only exists when it is newer than the channel's (a channel reset deletes them),
        // so it wins when present. Queued stays the live depth.
        cmd.CommandText = """
            SELECT d.name, SUM(d.status = 'Sent'), SUM(d.status = 'Filtered'), SUM(d.status = 'Queued'), SUM(d.status = 'Error'),
                   SUM(d.message_id > COALESCE(o.after_id, b.after_id, 0) AND d.status = 'Sent'),
                   SUM(d.message_id > COALESCE(o.after_id, b.after_id, 0) AND d.status = 'Filtered'),
                   SUM(d.message_id > COALESCE(o.after_id, b.after_id, 0) AND d.status = 'Error'),
                   MAX(COALESCE(o.reset_at, b.reset_at))
            FROM destinations d
            LEFT JOIN statistics_resets b ON b.channel_id = d.channel_id AND b.destination = ''
            LEFT JOIN statistics_resets o ON o.channel_id = d.channel_id AND o.destination = d.name
            WHERE d.channel_id = $c GROUP BY d.name;
            """;
        cmd.Parameters.AddWithValue("$c", channelId);
        var result = new Dictionary<string, DestinationStatistics>(StringComparer.Ordinal);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            result[r.GetString(0)] = new DestinationStatistics(r.GetInt64(5), r.GetInt64(6), r.GetInt64(3), r.GetInt64(7))
            {
                ResetAt = r.IsDBNull(8) ? null : FromMs(r.GetInt64(8)),
                Lifetime = new DestinationTotals(r.GetInt64(1), r.GetInt64(2), r.GetInt64(4)),
            };
        return result;
    }

    public Task ResetStatisticsAsync(string? channelId, string? destination, DateTimeOffset at, CancellationToken ct) => WriteAsync(async c =>
    {
        // Inside the write lock, so no message can be stored between reading the last id and recording it.
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$at", at.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$c", (object?)channelId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$d", destination ?? "");
            const string last = "(SELECT COALESCE(MAX(id), 0) FROM messages)";
            const string upsert = "ON CONFLICT (channel_id, destination) DO UPDATE SET after_id = excluded.after_id, reset_at = excluded.reset_at";
            cmd.CommandText = channelId is null
                // every channel: one channel-wide baseline each, and destination baselines go as they are now older
                ? $"""
                   INSERT INTO statistics_resets (channel_id, destination, after_id, reset_at)
                   SELECT channel_id, '', {last}, $at FROM (SELECT DISTINCT channel_id FROM messages UNION SELECT channel_id FROM statistics_resets) WHERE true
                   {upsert};
                   DELETE FROM statistics_resets WHERE destination <> '';
                   """
                : destination is null
                    ? $"""
                       INSERT INTO statistics_resets (channel_id, destination, after_id, reset_at) VALUES ($c, '', {last}, $at) {upsert};
                       DELETE FROM statistics_resets WHERE channel_id = $c AND destination <> '';
                       """
                    : $"INSERT INTO statistics_resets (channel_id, destination, after_id, reset_at) VALUES ($c, $d, {last}, $at) {upsert};";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return 0;
    }, ct);

    public async Task<IReadOnlyList<ThroughputBucket>> ThroughputAsync(string? channelId, DateTimeOffset since, TimeSpan bucket, CancellationToken ct)
    {
        var size = Math.Max(1000L, (long)bucket.TotalMilliseconds);
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT (received_at / $size) * $size AS b, COUNT(*), SUM(status = 'Error')
            FROM messages WHERE received_at >= $since {(channelId is null ? "" : "AND channel_id = $c")}
            GROUP BY b ORDER BY b;
            """;
        cmd.Parameters.AddWithValue("$size", size);
        cmd.Parameters.AddWithValue("$since", since.ToUnixTimeMilliseconds());
        if (channelId is not null) cmd.Parameters.AddWithValue("$c", channelId);
        var list = new List<ThroughputBucket>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            list.Add(new ThroughputBucket(FromMs(r.GetInt64(0)), r.GetInt64(1), r.GetInt64(2)));
        return list;
    }

    public async Task<IReadOnlyList<ErrorSummary>> ErrorsSinceAsync(DateTimeOffset since, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = c.CreateCommand();
        // a message errors either on the source side (parse, filter or transformer) or in one of its deliveries
        cmd.CommandText = """
            SELECT channel_id, COUNT(*), MAX(message_id),
                   (SELECT e.error FROM (
                        SELECT id AS message_id, error FROM messages WHERE channel_id = x.channel_id AND source_status = 'Error' AND received_at >= $t
                        UNION ALL
                        SELECT message_id, error FROM destinations WHERE channel_id = x.channel_id AND status = 'Error' AND updated_at >= $t) e
                    ORDER BY e.message_id DESC LIMIT 1)
            FROM (
                SELECT channel_id, id AS message_id FROM messages WHERE source_status = 'Error' AND received_at >= $t
                UNION ALL
                SELECT channel_id, message_id FROM destinations WHERE status = 'Error' AND updated_at >= $t) x
            GROUP BY channel_id;
            """;
        cmd.Parameters.AddWithValue("$t", since.ToUnixTimeMilliseconds());
        var list = new List<ErrorSummary>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            list.Add(new ErrorSummary(r.GetString(0), r.GetInt64(1), Str(r, 3), r.GetInt64(2)));
        return list;
    }

    private static IReadOnlyDictionary<string, string>? Metadata(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(json, Json);

    /// <summary>Deletes old messages in batches, so pruning never holds the write lock for long.
    /// Messages with a destination still queued are never pruned.</summary>
    public async Task<int> PruneAsync(string channelId, DateTimeOffset olderThan, bool keepErrors, CancellationToken ct)
    {
        var total = 0;
        while (true)
        {
            var deleted = await WriteAsync(async c =>
            {
                await using var cmd = c.CreateCommand();
                cmd.CommandText = """
                    DELETE FROM messages WHERE id IN (
                        SELECT id FROM messages m
                        WHERE m.channel_id = $c AND m.received_at < $t
                          AND NOT EXISTS (SELECT 1 FROM destinations d WHERE d.message_id = m.id AND d.status = 'Queued')
                          AND ($k = 0 OR (m.status <> 'Error' AND NOT EXISTS (SELECT 1 FROM destinations d WHERE d.message_id = m.id AND d.status = 'Error')))
                        LIMIT 2000);
                    """;
                cmd.Parameters.AddWithValue("$c", channelId);
                cmd.Parameters.AddWithValue("$t", olderThan.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("$k", keepErrors ? 1 : 0);
                return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
            total += deleted;
            if (deleted < 2000) return total;
        }
    }

    public async Task<int> PruneContentAsync(string channelId, DateTimeOffset olderThan, bool keepErrors, CancellationToken ct)
    {
        var total = 0;
        while (true)
        {
            var cleared = await WriteAsync(async c =>
            {
                await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct).ConfigureAwait(false);
                await using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                // the FTS triggers drop the search text along with the content
                cmd.CommandText = """
                    CREATE TEMP TABLE IF NOT EXISTS prune_ids (id INTEGER PRIMARY KEY);
                    DELETE FROM prune_ids;
                    INSERT INTO prune_ids (id)
                        SELECT id FROM messages m
                        WHERE m.channel_id = $c AND m.received_at < $t
                          AND (m.raw IS NOT NULL OR m.transformed IS NOT NULL OR m.response IS NOT NULL OR m.source_map IS NOT NULL
                               OR m.channel_map IS NOT NULL OR m.log IS NOT NULL
                               OR EXISTS (SELECT 1 FROM destinations d WHERE d.message_id = m.id AND (d.encoded IS NOT NULL OR d.response IS NOT NULL)))
                          AND NOT EXISTS (SELECT 1 FROM destinations d WHERE d.message_id = m.id AND d.status = 'Queued')
                          AND ($k = 0 OR (m.status <> 'Error' AND NOT EXISTS (SELECT 1 FROM destinations d WHERE d.message_id = m.id AND d.status = 'Error')))
                        LIMIT 2000;
                    UPDATE messages SET raw = NULL, transformed = NULL, response = NULL, source_map = NULL, channel_map = NULL, log = NULL
                        WHERE id IN (SELECT id FROM prune_ids);
                    UPDATE destinations SET encoded = NULL, response = NULL, channel_map = NULL
                        WHERE message_id IN (SELECT id FROM prune_ids);
                    SELECT COUNT(*) FROM prune_ids;
                    """;
                cmd.Parameters.AddWithValue("$c", channelId);
                cmd.Parameters.AddWithValue("$t", olderThan.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("$k", keepErrors ? 1 : 0);
                var count = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return count;
            }, ct).ConfigureAwait(false);
            total += cleared;
            if (cleared < 2000) return total;
        }
    }

    public async Task<bool> HasContentAsync(long messageId, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM messages WHERE id = $id AND (raw IS NOT NULL OR transformed IS NOT NULL);";
        cmd.Parameters.AddWithValue("$id", messageId);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    public async Task<bool> ExistsAsync(long messageId, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM messages WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", messageId);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    public Task<int> PruneEventsAsync(DateTimeOffset olderThan, CancellationToken ct) => WriteAsync(async c =>
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM events WHERE at < $t;";
        cmd.Parameters.AddWithValue("$t", olderThan.ToUnixTimeMilliseconds());
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }, ct);

    public Task AddEventAsync(string level, string? channelId, string text, CancellationToken ct) => WriteAsync(async c =>
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO events (at, level, channel_id, text) VALUES ($at, $l, $c, $t);";
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$l", level);
        cmd.Parameters.AddWithValue("$c", (object?)channelId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$t", text);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }, ct);

    public async Task<IReadOnlyList<EngineEvent>> EventsAsync(string? channelId, int limit, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT id, at, level, channel_id, text FROM events {(channelId is null ? "" : "WHERE channel_id = $c")} ORDER BY id DESC LIMIT {Math.Clamp(limit, 1, 1000)};";
        if (channelId is not null) cmd.Parameters.AddWithValue("$c", channelId);
        var list = new List<EngineEvent>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            list.Add(new EngineEvent(r.GetInt64(0), FromMs(r.GetInt64(1)), r.GetString(2), Str(r, 3), r.GetString(4)));
        return list;
    }

    private const string DestinationColumns =
        "message_id, idx, channel_id, name, status, encoded, response, error, filter_reason, attempts, next_attempt_at, sent_at, updated_at, channel_map, waiting";

    private DestinationRecord ReadDestination(SqliteDataReader r) => new()
    {
        MessageId = r.GetInt64(0),
        Index = r.GetInt32(1),
        ChannelId = r.GetString(2),
        Name = r.GetString(3),
        Status = Enum.Parse<MessageStatus>(r.GetString(4)),
        Encoded = Open(Str(r, 5)),
        Response = Open(Str(r, 6)),
        Error = Str(r, 7),
        FilterReason = Str(r, 8),
        Attempts = r.GetInt32(9),
        NextAttemptAt = r.IsDBNull(10) ? null : FromMs(r.GetInt64(10)),
        SentAt = r.IsDBNull(11) ? null : FromMs(r.GetInt64(11)),
        UpdatedAt = FromMs(r.GetInt64(12)),
        ChannelMap = r.IsDBNull(13) ? null : FromJson(Open(r.GetString(13))),
        WaitingForPrevious = r.GetInt64(14) != 0,
    };

    /// <summary>Turns free text into a safe FTS5 query: every word must match, as a prefix. Quotes stop users from
    /// injecting FTS syntax (NEAR, column filters) by accident.</summary>
    private static string? FtsQuery(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var terms = text.Split([' ', '\t', '|', '^', '~', '&'], StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Replace("\"", "", StringComparison.Ordinal))
            .Where(t => t.Length > 0)
            .Select(t => $"\"{t}\"*");
        var q = string.Join(' ', terms);
        return q.Length == 0 ? null : q;
    }

    /// <summary>A LIKE pattern matching the text anywhere, with the wildcards in it taken literally.</summary>
    private static string? Like(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null
        : "%" + text.Trim().Replace(@"\", @"\\", StringComparison.Ordinal).Replace("%", @"\%", StringComparison.Ordinal).Replace("_", @"\_", StringComparison.Ordinal) + "%";

    private async Task<T> WriteAsync<T>(Func<SqliteConnection, Task<T>> work, CancellationToken ct)
    {
        await _write.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var c = await OpenAsync(ct).ConfigureAwait(false);
            return await work(c).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        await ExecAsync(c, "PRAGMA foreign_keys = ON; PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 10000;", ct).ConfigureAwait(false);
        return c;
    }

    private static async Task ExecAsync(SqliteConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<object?> ScalarAsync(SqliteConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }

    private static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static DateTimeOffset FromMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);

    private static string ToJson(IReadOnlyDictionary<string, object?> map)
    {
        try
        {
            return JsonSerializer.Serialize(map, Json);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
        {
            // a script put something unserialisable in a map: keep the text form rather than fail the message
            var sb = new StringBuilder("{");
            sb.AppendJoin(',', map.Select(kv => $"{JsonSerializer.Serialize(kv.Key)}:{JsonSerializer.Serialize(Convert.ToString(kv.Value, CultureInfo.InvariantCulture))}"));
            return sb.Append('}').ToString();
        }
    }

    private static Dictionary<string, object?> FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, Json) ?? [];
        return doc.ToDictionary(kv => kv.Key, kv => (object?)(kv.Value.ValueKind switch
        {
            JsonValueKind.String => kv.Value.GetString(),
            JsonValueKind.Number => kv.Value.TryGetInt64(out var l) ? l : (object)kv.Value.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => kv.Value.GetRawText(),
        }));
    }

    // The write semaphore is deliberately not disposed: channels flush their last events while the
    // host shuts down, and the container may dispose the store first. SemaphoreSlim holds no handle
    // unless AvailableWaitHandle is used.
    public void Dispose() => SqliteConnection.ClearPool(new SqliteConnection(_connectionString));
}
