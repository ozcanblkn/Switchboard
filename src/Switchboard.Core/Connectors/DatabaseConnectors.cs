using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Npgsql;
using Switchboard.Channels;
using Switchboard.Pipeline;

namespace Switchboard.Connectors;

internal static class Databases
{
    public static DbConnection Create(DatabaseDriver driver, string connectionString)
    {
        var cs = Template.ResolveEnvironment(connectionString);
        return driver switch
        {
            DatabaseDriver.SqlServer => new SqlConnection(cs),
            DatabaseDriver.Postgres => new NpgsqlConnection(cs),
            DatabaseDriver.Sqlite => new SqliteConnection(cs),
            DatabaseDriver.MySql => new MySqlConnector.MySqlConnection(cs),
            _ => throw new NotSupportedException($"Database driver {driver} is not supported."),
        };
    }

    public static void AddParameter(DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = "@" + name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }

    /// <summary>Server names without credentials, for the console and logs.</summary>
    public static string Describe(DatabaseDriver driver, string connectionString)
    {
        try
        {
            var b = new DbConnectionStringBuilder { ConnectionString = Template.ResolveEnvironment(connectionString) };
            string? Get(params string[] keys) => keys.Select(k => b.TryGetValue(k, out var v) ? v?.ToString() : null).FirstOrDefault(v => !string.IsNullOrEmpty(v));
            var server = Get("Server", "Data Source", "Host", "Address");
            var db = Get("Database", "Initial Catalog");
            return $"{driver.ToString().ToLowerInvariant()} {server}{(db is null ? "" : "/" + db)}";
        }
        catch (ArgumentException)
        {
            return driver.ToString().ToLowerInvariant();
        }
    }

    public static object? Normalize(object value) => value switch
    {
        DBNull => null,
        DateTime d => d.ToString("o", CultureInfo.InvariantCulture),
        DateTimeOffset d => d.ToString("o", CultureInfo.InvariantCulture),
        byte[] b => Convert.ToBase64String(b),
        Guid g => g.ToString(),
        _ => value,
    };
}

/// <summary>Polls a query and turns each row into a message. A row's <c>afterRead</c> statement only runs once the
/// channel has accepted the row, so a crash between the two re-reads the row rather than losing it.</summary>
public sealed class DatabaseSourceConnector(DatabaseSource settings, ILogger logger) : ISourceConnector, IReportsActivity
{
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public string Endpoint => $"Database {Databases.Describe(settings.Driver, settings.ConnectionString)}";

    public Task StartAsync(MessageHandler handler, CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = PollAsync(handler, _cts.Token);
        return Task.CompletedTask;
    }

    public ConnectorActivity? Activity { get; set; }

    private async Task PollAsync(MessageHandler handler, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, settings.PollSeconds)));
        try
        {
            do
            {
                try
                {
                    await Activity.PollAsync(handler, h => ReadAsync(h, ct)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is DbException or InvalidOperationException or ArgumentException)
                {
                    logger.LogWarning("{Endpoint}: {Error}", Endpoint, ex.Message);
                }
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal async Task ReadAsync(MessageHandler handler, CancellationToken ct)
    {
        await using var connection = Databases.Create(settings.Driver, settings.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        var rows = new List<Dictionary<string, object?>>();
        await using (var query = connection.CreateCommand())
        {
            query.CommandText = settings.Query;
            await using var reader = await query.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (rows.Count < settings.MaxRows && await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < reader.FieldCount; i++) row[reader.GetName(i)] = Databases.Normalize(reader.GetValue(i));
                rows.Add(row);
            }
        }

        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            var content = settings.MessageColumn is { } column
                ? Convert.ToString(row.GetValueOrDefault(column), CultureInfo.InvariantCulture) ?? ""
                : JsonSerializer.Serialize(row);
            var sourceMap = new Dictionary<string, object?>(row, StringComparer.OrdinalIgnoreCase) { ["connector"] = "database" };
            try
            {
                await handler(new InboundMessage(content, sourceMap), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // the channel could not take it (stopping, store unavailable): leave the row for the next poll
                logger.LogWarning("{Endpoint}: row left for the next poll: {Error}", Endpoint, ex.Message);
                return;
            }
            if (settings.AfterRead is { Length: > 0 } after)
            {
                await using var update = connection.CreateCommand();
                update.CommandText = after;
                foreach (var (name, value) in row) Databases.AddParameter(update, name, value);
                await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (_cts is null) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loop is not null) await _loop.ConfigureAwait(false);
        _cts.Dispose();
        _cts = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);
}

/// <summary>Runs a parameterised statement per message. Failing to reach the server is retried; an error the server
/// reports about the statement itself (constraint, syntax) is permanent unless the driver marks it transient.</summary>
public sealed class DatabaseDestinationConnector(DatabaseDestination settings) : IDestinationConnector
{
    public string Endpoint => $"Database {Databases.Describe(settings.Driver, settings.ConnectionString)}";

    public async Task<SendResult> SendAsync(OutboundMessage message, CancellationToken ct)
    {
        await using var connection = Databases.Create(settings.Driver, settings.ConnectionString);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
            await connection.OpenAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return SendResult.Transient($"Could not connect: {ex.Message}");
        }

        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = settings.Statement;
            cmd.CommandTimeout = settings.TimeoutSeconds;
            Databases.AddParameter(cmd, "message", message.Content);
            foreach (var (name, template) in settings.Parameters)
                Databases.AddParameter(cmd, name, Template.Render(template, message.Context));
            var rows = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return SendResult.Ok($"{rows} row{(rows == 1 ? "" : "s")} affected");
        }
        catch (DbException ex)
        {
            return ex.IsTransient ? SendResult.Transient(ex.Message) : SendResult.Permanent(ex.Message);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
