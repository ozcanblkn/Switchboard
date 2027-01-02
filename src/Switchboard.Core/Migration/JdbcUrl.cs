using System.Data.Common;
using System.Text.RegularExpressions;
using Switchboard.Channels;

namespace Switchboard.Migration;

/// <summary>The outcome of turning a JDBC URL into an ADO.NET connection string.</summary>
/// <param name="Driver">Null when Switchboard has no driver for the database.</param>
/// <param name="ConnectionString">Null when the URL could not be read.</param>
/// <param name="Notes">Things the operator should check, such as URL properties that have no equivalent.</param>
public sealed record JdbcConversion(DatabaseDriver? Driver, string? ConnectionString, IReadOnlyList<string> Notes);

/// <summary>
/// Converts the JDBC URLs Mirth database connectors use (Microsoft and jTDS SQL Server drivers, PostgreSQL, MySQL and MariaDB, SQLite)
/// to connection strings for the ADO.NET providers Switchboard ships with. Passwords are never copied: the caller
/// passes a <c>${env:NAME}</c> placeholder, so secrets stay out of channel files.
/// </summary>
public static partial class JdbcUrl
{
    public static JdbcConversion Convert(string? driverClass, string? url, string? username, string? password)
    {
        url = url?.Trim() ?? "";
        var notes = new List<string>();
        var driver = DriverFor(driverClass, url);
        if (driver is null)
        {
            var name = url.StartsWith("jdbc:", StringComparison.OrdinalIgnoreCase) ? url.Split(':')[1] : driverClass;
            notes.Add($"Switchboard has no driver for '{name}'. It supports SQL Server, PostgreSQL, MySQL, MariaDB and SQLite.");
            return new JdbcConversion(null, null, notes);
        }
        if (url.Contains("${", StringComparison.Ordinal))
            notes.Add("The URL uses Mirth variables (${...}); replace them with real values or ${env:NAME}.");

        var builder = new DbConnectionStringBuilder();
        var ok = driver switch
        {
            DatabaseDriver.SqlServer when url.StartsWith("jdbc:jtds:", StringComparison.OrdinalIgnoreCase) => Jtds(url, builder, notes),
            DatabaseDriver.SqlServer => SqlServer(url, builder, notes),
            DatabaseDriver.Postgres => Postgres(url, builder, notes),
            DatabaseDriver.MySql => MySql(url, builder, notes),
            _ => Sqlite(url, builder, notes),
        };
        if (!ok)
        {
            notes.Insert(0, $"Could not read the JDBC URL '{Redact(url)}'; write the connection string by hand.");
            return new JdbcConversion(driver, null, notes);
        }

        if (driver != DatabaseDriver.Sqlite)
        {
            var userKey = driver switch { DatabaseDriver.SqlServer => "User Id", DatabaseDriver.MySql => "User ID", _ => "Username" };
            if (!string.IsNullOrEmpty(username) && !builder.ContainsKey(userKey)) builder[userKey] = username;
            if (!string.IsNullOrEmpty(password)) builder["Password"] = password;
        }
        return new JdbcConversion(driver, builder.ConnectionString, notes);
    }

    private static DatabaseDriver? DriverFor(string? driverClass, string url)
    {
        if (url.StartsWith("jdbc:sqlserver:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("jdbc:jtds:sqlserver:", StringComparison.OrdinalIgnoreCase))
            return DatabaseDriver.SqlServer;
        if (url.StartsWith("jdbc:postgresql:", StringComparison.OrdinalIgnoreCase)) return DatabaseDriver.Postgres;
        if (url.StartsWith("jdbc:sqlite:", StringComparison.OrdinalIgnoreCase)) return DatabaseDriver.Sqlite;
        if (url.StartsWith("jdbc:mysql:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("jdbc:mariadb:", StringComparison.OrdinalIgnoreCase)) return DatabaseDriver.MySql;
        if (url.StartsWith("jdbc:", StringComparison.OrdinalIgnoreCase)) return null;
        return driverClass switch
        {
            "com.microsoft.sqlserver.jdbc.SQLServerDriver" or "net.sourceforge.jtds.jdbc.Driver" => DatabaseDriver.SqlServer,
            "org.postgresql.Driver" => DatabaseDriver.Postgres,
            "org.sqlite.JDBC" => DatabaseDriver.Sqlite,
            "com.mysql.cj.jdbc.Driver" or "com.mysql.jdbc.Driver" or "org.mariadb.jdbc.Driver" => DatabaseDriver.MySql,
            _ => null,
        };
    }

    // jdbc:sqlserver://host[\instance][:port][;property=value]...
    private static bool SqlServer(string url, DbConnectionStringBuilder b, List<string> notes)
    {
        const string prefix = "jdbc:sqlserver://";
        if (!url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var parts = url[prefix.Length..].Split(';', StringSplitOptions.RemoveEmptyEntries);
        var server = parts.Length > 0 && !parts[0].Contains('=', StringComparison.Ordinal) ? parts[0] : "";
        var properties = parts.Skip(server.Length > 0 ? 1 : 0).Select(Pair).ToList();
        if (properties.FirstOrDefault(p => p.Key.Equals("serverName", StringComparison.OrdinalIgnoreCase)).Value is { } named && server.Length == 0)
            server = named;
        if (server.Length == 0) return false;
        b["Server"] = SqlServerAddress(server, properties.FirstOrDefault(p => p.Key.Equals("portNumber", StringComparison.OrdinalIgnoreCase)).Value);
        MapSqlServerProperties(properties.Where(p => !p.Key.Equals("serverName", StringComparison.OrdinalIgnoreCase) && !p.Key.Equals("portNumber", StringComparison.OrdinalIgnoreCase)), b, notes);
        return true;
    }

    // jdbc:jtds:sqlserver://host[:port][/database][;property=value]...
    private static bool Jtds(string url, DbConnectionStringBuilder b, List<string> notes)
    {
        const string prefix = "jdbc:jtds:sqlserver://";
        if (!url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var parts = url[prefix.Length..].Split(';', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        var address = parts[0];
        var slash = address.IndexOf('/', StringComparison.Ordinal);
        if (slash >= 0)
        {
            if (address[(slash + 1)..] is { Length: > 0 } database) b["Database"] = database;
            address = address[..slash];
        }
        if (address.Length == 0) return false;
        var properties = parts.Skip(1).Select(Pair).ToList();
        var instance = properties.FirstOrDefault(p => p.Key.Equals("instance", StringComparison.OrdinalIgnoreCase)).Value;
        b["Server"] = SqlServerAddress(instance is null ? address : $"{address.Split(':')[0]}\\{instance}", instance is null ? null : address.Split(':').ElementAtOrDefault(1));
        MapSqlServerProperties(properties.Where(p => !p.Key.Equals("instance", StringComparison.OrdinalIgnoreCase)), b, notes);
        return true;
    }

    private static string SqlServerAddress(string server, string? port)
    {
        var colon = server.LastIndexOf(':');
        if (colon > 0 && port is null)
        {
            port = server[(colon + 1)..];
            server = server[..colon];
        }
        return port is { Length: > 0 } ? $"{server},{port}" : server;
    }

    private static void MapSqlServerProperties(IEnumerable<KeyValuePair<string, string>> properties, DbConnectionStringBuilder b, List<string> notes)
    {
        var encryptSet = false;
        foreach (var (key, value) in properties)
        {
            switch (key.ToLowerInvariant())
            {
                case "databasename" or "database": b["Database"] = value; break;
                case "user": b["User Id"] = value; break;
                case var secret when IsSecret(secret): notes.Add(SecretNote(key)); break;
                case "integratedsecurity" when value.Equals("true", StringComparison.OrdinalIgnoreCase): b["Integrated Security"] = "true"; break;
                case "encrypt" or "ssl":
                    b["Encrypt"] = value.Equals("false", StringComparison.OrdinalIgnoreCase) || value.Equals("off", StringComparison.OrdinalIgnoreCase) ? "false" : "true";
                    encryptSet = true;
                    break;
                case "trustservercertificate": b["TrustServerCertificate"] = value; break;
                case "applicationname" or "appname": b["Application Name"] = value; break;
                case "logintimeout" or "logintimeoutseconds": b["Connect Timeout"] = value; break;
                default: notes.Add($"The JDBC property '{key}={value}' has no direct equivalent and was left out."); break;
            }
        }
        if (!encryptSet)
            notes.Add("The .NET SQL Server client encrypts connections by default; if the server has no trusted certificate, add TrustServerCertificate=true or Encrypt=false.");
    }

    // jdbc:postgresql://host[:port][/database][?property=value&...]
    private static bool Postgres(string url, DbConnectionStringBuilder b, List<string> notes)
    {
        const string prefix = "jdbc:postgresql://";
        if (!url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var rest = url[prefix.Length..];
        var query = "";
        if (rest.IndexOf('?', StringComparison.Ordinal) is var q and >= 0)
        {
            query = rest[(q + 1)..];
            rest = rest[..q];
        }
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        var hosts = slash >= 0 ? rest[..slash] : rest;
        if (slash >= 0 && rest[(slash + 1)..] is { Length: > 0 } database) b["Database"] = Uri.UnescapeDataString(database);
        if (hosts.Length == 0) return false;
        // a single host:port splits into Host and Port; several hosts stay as Npgsql's host:port list
        if (!hosts.Contains(',', StringComparison.Ordinal) && hosts.LastIndexOf(':') is var colon and > 0 && !hosts.EndsWith(']'))
        {
            b["Host"] = hosts[..colon];
            b["Port"] = hosts[(colon + 1)..];
        }
        else b["Host"] = hosts;

        foreach (var (key, value) in query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(Pair))
        {
            switch (key.ToLowerInvariant())
            {
                case "user": b["Username"] = Uri.UnescapeDataString(value); break;
                case var secret when IsSecret(secret): notes.Add(SecretNote(key)); break;
                case "ssl" when value.Equals("true", StringComparison.OrdinalIgnoreCase): b["SSL Mode"] = "Require"; break;
                case "sslmode": b["SSL Mode"] = value; break;
                case "applicationname": b["Application Name"] = Uri.UnescapeDataString(value); break;
                case "connecttimeout": b["Timeout"] = value; break;
                case "currentschema": b["Search Path"] = Uri.UnescapeDataString(value); break;
                default: notes.Add($"The JDBC property '{key}={value}' has no direct equivalent and was left out."); break;
            }
        }
        return true;
    }

    // jdbc:mysql://host[:port][/database][?property=value&...], and the same with jdbc:mariadb:
    private static bool MySql(string url, DbConnectionStringBuilder b, List<string> notes)
    {
        var scheme = url.StartsWith("jdbc:mariadb://", StringComparison.OrdinalIgnoreCase) ? "jdbc:mariadb://" : "jdbc:mysql://";
        if (!url.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return false;
        var rest = url[scheme.Length..];
        var query = "";
        if (rest.IndexOf('?', StringComparison.Ordinal) is var q and >= 0)
        {
            query = rest[(q + 1)..];
            rest = rest[..q];
        }
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        var host = slash >= 0 ? rest[..slash] : rest;
        if (slash >= 0 && rest[(slash + 1)..] is { Length: > 0 } database) b["Database"] = Uri.UnescapeDataString(database);
        if (host.Length == 0) return false;
        if (host.Contains(',', StringComparison.Ordinal))
        {
            // MySqlConnector takes a list of servers but one port for all of them
            b["Server"] = string.Join(",", host.Split(',').Select(h => h.Split(':')[0]));
            notes.Add("The URL lists several hosts; MySqlConnector uses one port for all of them, so check Port.");
        }
        else if (host.LastIndexOf(':') is var colon and > 0)
        {
            b["Server"] = host[..colon];
            b["Port"] = host[(colon + 1)..];
        }
        else b["Server"] = host;

        foreach (var (key, value) in query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(Pair))
        {
            switch (key.ToLowerInvariant())
            {
                case "user": b["User ID"] = Uri.UnescapeDataString(value); break;
                case var secret when IsSecret(secret): notes.Add(SecretNote(key)); break;
                case "usessl" or "requiressl": b["SslMode"] = value.Equals("true", StringComparison.OrdinalIgnoreCase) ? "Required" : "None"; break;
                case "sslmode": b["SslMode"] = value.Replace("_", "", StringComparison.Ordinal); break;
                // JDBC counts milliseconds, MySqlConnector seconds
                case "connecttimeout" when int.TryParse(value, out var ms): b["Connection Timeout"] = Math.Max(1, ms / 1000).ToString(System.Globalization.CultureInfo.InvariantCulture); break;
                case "characterencoding" or "useunicode" or "servertimezone" or "allowpublickeyretrieval": break;
                default: notes.Add($"The JDBC property '{key}={value}' has no direct equivalent and was left out."); break;
            }
        }
        return true;
    }

    // jdbc:sqlite:path or jdbc:sqlite::memory:
    private static bool Sqlite(string url, DbConnectionStringBuilder b, List<string> notes)
    {
        const string prefix = "jdbc:sqlite:";
        if (!url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var path = url[prefix.Length..];
        if (path.Length == 0) return false;
        if (path == ":memory:") notes.Add("An in-memory SQLite database starts empty every time the channel starts.");
        b["Data Source"] = path;
        return true;
    }

    private static KeyValuePair<string, string> Pair(string text)
    {
        var eq = text.IndexOf('=', StringComparison.Ordinal);
        return eq < 0 ? new(text.Trim(), "") : new(text[..eq].Trim(), text[(eq + 1)..].Trim());
    }

    // notes end up in the console, the API response and the command line output, so no secret value may reach them:
    // password, sslpassword, keyStoreSecret, trustStorePassword, accessToken and the like
    private static bool IsSecret(string key) => SecretKey().IsMatch(key);

    private static string SecretNote(string key) => $"The URL holds a secret ('{key}'); it was not copied. Set it with ${{env:NAME}}.";

    private static string Redact(string url) => SecretProperty().Replace(url, m => m.Groups["key"].Value + "=***");

    [GeneratedRegex("password|passwd|pwd|secret|token|passphrase", RegexOptions.IgnoreCase)]
    private static partial Regex SecretKey();

    [GeneratedRegex(@"(?<key>[\w.-]*(?:password|passwd|pwd|secret|token|passphrase)[\w.-]*)\s*=[^;&]*", RegexOptions.IgnoreCase)]
    private static partial Regex SecretProperty();
}
