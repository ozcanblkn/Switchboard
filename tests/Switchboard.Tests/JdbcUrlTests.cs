using Switchboard.Channels;
using Switchboard.Migration;

namespace Switchboard.Tests;

public sealed class JdbcUrlTests
{
    [Fact]
    public void Sql_server_urls_become_sqlclient_connection_strings()
    {
        var r = JdbcUrl.Convert("com.microsoft.sqlserver.jdbc.SQLServerDriver",
            "jdbc:sqlserver://sql01.north.example:1433;databaseName=Lab;encrypt=true;trustServerCertificate=true", "writer", "${env:PW}");

        Assert.Equal(DatabaseDriver.SqlServer, r.Driver);
        Assert.Equal("Server=sql01.north.example,1433;Database=Lab;Encrypt=true;TrustServerCertificate=true;User Id=writer;Password=${env:PW}", r.ConnectionString);
        Assert.Empty(r.Notes);
    }

    [Fact]
    public void Named_instances_and_unknown_properties_are_handled()
    {
        var r = JdbcUrl.Convert(null, @"jdbc:sqlserver://sql02\LAB;databaseName=Lab;sendStringParametersAsUnicode=false", null, null);

        Assert.Equal(@"Server=sql02\LAB;Database=Lab", r.ConnectionString);
        Assert.Contains(r.Notes, n => n.Contains("sendStringParametersAsUnicode", StringComparison.Ordinal));
        Assert.Contains(r.Notes, n => n.Contains("encrypts connections by default", StringComparison.Ordinal));
    }

    [Fact]
    public void Jtds_urls_are_read()
    {
        var r = JdbcUrl.Convert("net.sourceforge.jtds.jdbc.Driver", "jdbc:jtds:sqlserver://legacy.north.example:1433/Adt;instance=SQLEXPRESS", "u", null);

        Assert.Equal(DatabaseDriver.SqlServer, r.Driver);
        Assert.Equal(@"Database=Adt;Server=legacy.north.example\SQLEXPRESS,1433;User Id=u", r.ConnectionString);
    }

    [Fact]
    public void Postgres_urls_become_npgsql_connection_strings()
    {
        var r = JdbcUrl.Convert("org.postgresql.Driver", "jdbc:postgresql://pg.north.example:5433/interface?ssl=true&currentSchema=hl7&user=poller", null, "${env:PG}");

        Assert.Equal(DatabaseDriver.Postgres, r.Driver);
        Assert.Equal("Database=interface;Host=pg.north.example;Port=5433;SSL Mode=Require;Search Path=hl7;Username=poller;Password=${env:PG}", r.ConnectionString);
    }

    [Fact]
    public void Passwords_in_the_url_are_never_copied()
    {
        var r = JdbcUrl.Convert(null, "jdbc:postgresql://pg/db?password=hunter2", null, null);

        Assert.DoesNotContain("hunter2", r.ConnectionString);
        Assert.Contains(r.Notes, n => n.Contains("password", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("jdbc:postgresql://pg/db?sslpassword=hunter2&sslmode=require")]
    [InlineData("jdbc:sqlserver://sql01;trustStorePassword=hunter2;databaseName=Lab")]
    [InlineData("jdbc:sqlserver://sql01;keyStoreSecret=hunter2")]
    [InlineData("jdbc:jtds:sqlserver://sql01/Lab;PASSWORD=hunter2")]
    // unreadable URLs are quoted back in the note
    [InlineData("jdbc:sqlserver://;password=hunter2;databaseName=Lab")]
    [InlineData("jdbc:postgresql://?password=hunter2")]
    public void Secret_url_properties_never_reach_the_notes_or_the_connection_string(string url)
    {
        var r = JdbcUrl.Convert(null, url, null, null);

        Assert.NotNull(r.Driver);
        Assert.DoesNotContain("hunter2", r.ConnectionString ?? "", StringComparison.Ordinal);
        Assert.All(r.Notes, n => Assert.DoesNotContain("hunter2", n, StringComparison.Ordinal));
        Assert.Contains(r.Notes, n => n.Contains("it was not copied", StringComparison.Ordinal) || n.Contains("=***", StringComparison.Ordinal));
    }

    [Fact]
    public void Sqlite_urls_keep_the_path()
    {
        var r = JdbcUrl.Convert("org.sqlite.JDBC", "jdbc:sqlite:/data/north.db", "ignored", "ignored");

        Assert.Equal(DatabaseDriver.Sqlite, r.Driver);
        Assert.Equal("Data Source=/data/north.db", r.ConnectionString);
    }

    [Fact]
    public void Mysql_and_mariadb_urls_become_mysqlconnector_connection_strings()
    {
        var r = JdbcUrl.Convert("com.mysql.cj.jdbc.Driver", "jdbc:mysql://mysql.north.example:3307/lab?useSSL=true&connectTimeout=5000&serverTimezone=UTC", "reader", "${env:MY}");

        Assert.Equal(DatabaseDriver.MySql, r.Driver);
        Assert.Equal("Database=lab;Server=mysql.north.example;Port=3307;SslMode=Required;Connection Timeout=5;User ID=reader;Password=${env:MY}", r.ConnectionString);
        Assert.Empty(r.Notes);

        var maria = JdbcUrl.Convert("org.mariadb.jdbc.Driver", "jdbc:mariadb://db/north?password=hunter2", null, null);
        Assert.Equal(DatabaseDriver.MySql, maria.Driver);
        Assert.Equal("Database=north;Server=db", maria.ConnectionString);
        Assert.Contains(maria.Notes, n => n.Contains("not copied", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("oracle.jdbc.driver.OracleDriver", "jdbc:oracle:thin:@dwh:1521:DWH", "oracle")]
    [InlineData("com.ibm.db2.jcc.DB2Driver", "jdbc:db2://dwh:50000/DWH", "db2")]
    public void Other_databases_are_reported_as_unsupported(string driver, string url, string name)
    {
        var r = JdbcUrl.Convert(driver, url, "u", "p");

        Assert.Null(r.Driver);
        Assert.Null(r.ConnectionString);
        Assert.Contains(name, Assert.Single(r.Notes), StringComparison.Ordinal);
    }

    [Fact]
    public void Urls_that_cannot_be_read_are_reported()
    {
        var r = JdbcUrl.Convert("org.postgresql.Driver", "jdbc:postgresql:interface", null, null);

        Assert.Equal(DatabaseDriver.Postgres, r.Driver);
        Assert.Null(r.ConnectionString);
        Assert.StartsWith("Could not read the JDBC URL", r.Notes[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Mirth_variables_in_the_url_are_flagged()
    {
        var r = JdbcUrl.Convert(null, "jdbc:postgresql://${dbHost}/north", null, null);

        Assert.Contains(r.Notes, n => n.Contains("Mirth variables", StringComparison.Ordinal));
    }
}
