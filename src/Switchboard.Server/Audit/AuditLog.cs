using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Switchboard.Server.Audit;

/// <summary>One thing a person (or an API key) did: who, with which role, what, to what, from where.</summary>
public sealed record AuditEntry
{
    public long Id { get; init; }
    public DateTimeOffset Time { get; init; }
    public string? User { get; init; }
    public string? Role { get; init; }
    public required string Action { get; init; }
    public string? Target { get; init; }
    public string? Detail { get; init; }
    public string? Address { get; init; }
}

public sealed record AuditQuery
{
    public string? User { get; init; }

    /// <summary>An exact action (<c>channel.stop</c>) or a group (<c>channel</c> matches every <c>channel.*</c>).</summary>
    public string? Action { get; init; }

    public string? Target { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }

    /// <summary>Keyset paging: entries with a smaller id than this, i.e. older ones.</summary>
    public long? Before { get; init; }

    public int Limit { get; init; } = 100;
}

public sealed record AuditPage(IReadOnlyList<AuditEntry> Items, long? NextBefore);

/// <summary>
/// The audit trail, in its own SQLite file next to the message store so it has its own lifecycle and retention and
/// can be copied or archived on its own. Entries are append-only: a trigger refuses updates, and the only delete is
/// pruning past the retention period.
/// </summary>
public sealed class AuditLog
{
    private const int SchemaVersion = 1;
    private const int MaxText = 2000;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly TimeProvider _time;
    private readonly ILogger? _log;

    public AuditLog(string path, ILogger<AuditLog>? log = null, TimeProvider? time = null)
    {
        _log = log;
        _time = time ?? TimeProvider.System;
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (dir is not null) Directory.CreateDirectory(dir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 30,
        }.ToString();
        Initialize();
    }

    private void Initialize()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode = WAL;";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (version >= SchemaVersion) return;
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS audit (
                id       INTEGER PRIMARY KEY AUTOINCREMENT,
                time     INTEGER NOT NULL,
                username TEXT,
                role     TEXT,
                action   TEXT    NOT NULL,
                target   TEXT,
                detail   TEXT,
                address  TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_audit_time ON audit (time);
            CREATE INDEX IF NOT EXISTS ix_audit_user ON audit (username COLLATE NOCASE, id DESC);
            CREATE INDEX IF NOT EXISTS ix_audit_action ON audit (action, id DESC);
            CREATE INDEX IF NOT EXISTS ix_audit_target ON audit (target, id DESC);
            CREATE TRIGGER IF NOT EXISTS audit_append_only BEFORE UPDATE ON audit BEGIN
                SELECT RAISE(ABORT, 'audit entries cannot be changed');
            END;
            PRAGMA user_version = {SchemaVersion};
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Records an entry. A failing audit write is logged, not thrown: the action it describes has already happened.</summary>
    public async Task AppendAsync(string action, string? user, string? role, string? target, string? detail, string? address)
    {
        // not cancellable on purpose: a client that disconnects mid-request must still leave its trace
        await _write.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var c = Open();
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO audit (time, username, role, action, target, detail, address) VALUES ($time, $user, $role, $action, $target, $detail, $address);";
            cmd.Parameters.AddWithValue("$time", _time.GetUtcNow().ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$user", Clip(user, 200));
            cmd.Parameters.AddWithValue("$role", Clip(role, 50));
            cmd.Parameters.AddWithValue("$action", Clip(action, 100));
            cmd.Parameters.AddWithValue("$target", Clip(target, 300));
            cmd.Parameters.AddWithValue("$detail", Clip(detail, MaxText));
            cmd.Parameters.AddWithValue("$address", Clip(address, 64));
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            _log?.LogError(ex, "Could not write the audit entry {Action} by {User} on {Target}", action, user, target);
        }
        finally
        {
            _write.Release();
        }
    }

    public async Task<AuditPage> QueryAsync(AuditQuery query, CancellationToken ct)
    {
        await using var c = Open();
        await using var cmd = c.CreateCommand();
        var where = new List<string>();
        if (!string.IsNullOrEmpty(query.User))
        {
            where.Add("username = $user COLLATE NOCASE");
            cmd.Parameters.AddWithValue("$user", query.User);
        }
        if (!string.IsNullOrEmpty(query.Action))
        {
            // group match with a range instead of LIKE, so '_' and '%' in input mean nothing and the index is used
            where.Add("(action = $action OR (action >= $group AND action < $groupEnd))");
            cmd.Parameters.AddWithValue("$action", query.Action);
            cmd.Parameters.AddWithValue("$group", query.Action + ".");
            cmd.Parameters.AddWithValue("$groupEnd", query.Action + "/");
        }
        if (!string.IsNullOrEmpty(query.Target))
        {
            where.Add("target = $target");
            cmd.Parameters.AddWithValue("$target", query.Target);
        }
        if (query.From is { } from)
        {
            where.Add("time >= $from");
            cmd.Parameters.AddWithValue("$from", from.ToUnixTimeMilliseconds());
        }
        if (query.To is { } to)
        {
            where.Add("time < $to");
            cmd.Parameters.AddWithValue("$to", to.ToUnixTimeMilliseconds());
        }
        if (query.Before is { } before)
        {
            where.Add("id < $before");
            cmd.Parameters.AddWithValue("$before", before);
        }
        var limit = Math.Clamp(query.Limit, 1, 1000);
        cmd.CommandText = $"SELECT id, time, username, role, action, target, detail, address FROM audit {(where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "")} ORDER BY id DESC LIMIT {limit + 1};";

        var items = new List<AuditEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            items.Add(new AuditEntry
            {
                Id = reader.GetInt64(0),
                Time = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
                User = reader.IsDBNull(2) ? null : reader.GetString(2),
                Role = reader.IsDBNull(3) ? null : reader.GetString(3),
                Action = reader.GetString(4),
                Target = reader.IsDBNull(5) ? null : reader.GetString(5),
                Detail = reader.IsDBNull(6) ? null : reader.GetString(6),
                Address = reader.IsDBNull(7) ? null : reader.GetString(7),
            });
        }
        // one extra row tells whether there is an older page without a second COUNT query
        if (items.Count <= limit) return new AuditPage(items, null);
        items.RemoveAt(limit);
        return new AuditPage(items, items[^1].Id);
    }

    /// <summary>Walks every page of a query, newest first, up to <paramref name="max"/> entries.</summary>
    public async IAsyncEnumerable<AuditEntry> AllAsync(AuditQuery query, int max, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var page = query with { Limit = 1000 };
        var count = 0;
        while (true)
        {
            var result = await QueryAsync(page, ct).ConfigureAwait(false);
            foreach (var entry in result.Items)
            {
                if (count++ >= max) yield break;
                yield return entry;
            }
            if (result.NextBefore is null) yield break;
            page = page with { Before = result.NextBefore };
        }
    }

    /// <summary>Deletes entries older than <paramref name="retentionDays"/> days and returns how many.</summary>
    public async Task<int> PruneAsync(int retentionDays, CancellationToken ct)
    {
        if (retentionDays <= 0) return 0;
        await _write.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var c = Open();
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM audit WHERE time < $cutoff;";
            cmd.Parameters.AddWithValue("$cutoff", _time.GetUtcNow().AddDays(-retentionDays).ToUnixTimeMilliseconds());
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }

    private static object Clip(string? value, int max) =>
        value is null ? DBNull.Value : value.Length <= max ? value : value[..(max - 1)] + "…";
}
