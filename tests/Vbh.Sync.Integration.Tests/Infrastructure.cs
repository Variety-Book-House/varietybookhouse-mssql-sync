using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Vbh.Sync.Integration.Tests;

/// <summary>
/// [SqlFact] runs only when VBH_SYNC_TEST_CONN points at a disposable SQL Server (e.g. the local
/// Docker container) and sql/install.sql exists. Never point it at a production server: the
/// fixture RESTOREs and DROPs its own uniquely named scratch database.
/// </summary>
public sealed class SqlFactAttribute : FactAttribute
{
    public SqlFactAttribute()
    {
        var reason = TestEnv.SkipReason();
        if (reason != null) Skip = reason;
    }
}

public static class TestEnv
{
    public const string ConnVar = "VBH_SYNC_TEST_CONN";
    public const string BackupPath = "/backup/Variety_Book_House_DB_New_20062026.bak";

    public static string? Conn => Environment.GetEnvironmentVariable(ConnVar);

    public static string? SkipReason()
    {
        if (string.IsNullOrWhiteSpace(Conn)) return ConnVar + " is not set; integration tests skipped.";
        if (InstallScript() == null) return "sql/install.sql not found; integration tests skipped.";
        return null;
    }

    public static string? RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "VbhSync.sln"))) dir = dir.Parent;
        return dir?.FullName;
    }

    public static string? InstallScript()
    {
        var root = RepoRoot();
        if (root == null) return null;
        var p = Path.Combine(root, "sql", "install.sql");
        return File.Exists(p) ? p : null;
    }

    /// <summary>Splits a sqlcmd script on GO lines and drops sqlcmd directives (":on error exit").</summary>
    public static IEnumerable<string> Batches(string script)
    {
        var lines = script.Replace("\r\n", "\n").Split('\n').Where(l => !l.TrimStart().StartsWith(":", StringComparison.Ordinal));
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            if (Regex.IsMatch(line, @"^\s*GO\s*(--.*)?$", RegexOptions.IgnoreCase))
            {
                if (sb.ToString().Trim().Length > 0) yield return sb.ToString();
                sb.Clear();
            }
            else sb.AppendLine(line);
        }
        if (sb.ToString().Trim().Length > 0) yield return sb.ToString();
    }
}

/// <summary>Restores a fresh scratch copy of the billing DB, runs sql/install.sql, drops it at the end.</summary>
public sealed class ScratchDatabase : IDisposable
{
    public string Name { get; } = "VBH_SyncIT_" + Guid.NewGuid().ToString("N").Substring(0, 10);
    public string ConnectionString { get; } = "";
    private readonly bool _created;

    public ScratchDatabase()
    {
        if (TestEnv.SkipReason() != null) return;
        var master = new SqlConnectionStringBuilder(TestEnv.Conn) { InitialCatalog = "master", ConnectTimeout = 15 }.ConnectionString;
        Exec(master, $@"RESTORE DATABASE [{Name}] FROM DISK = N'{TestEnv.BackupPath}' WITH FILE = 2,
            MOVE N'Variety_Book_House_DB_New' TO N'/var/opt/mssql/data/{Name}.mdf',
            MOVE N'Variety_Book_House_DB_New_log' TO N'/var/opt/mssql/data/{Name}_log.ldf', RECOVERY", 600);
        _created = true;
        // Restores of the same backup share a broker GUID; give this copy its own before install.sql enables it.
        Exec(master, $"ALTER DATABASE [{Name}] SET NEW_BROKER WITH ROLLBACK IMMEDIATE", 120);
        ConnectionString = new SqlConnectionStringBuilder(TestEnv.Conn) { InitialCatalog = Name, ConnectTimeout = 15, ApplicationName = "VbhSyncIT" }.ConnectionString;

        var script = File.ReadAllText(TestEnv.InstallScript()!);
        using (var conn = new SqlConnection(ConnectionString))
        {
            conn.Open();
            foreach (var batch in TestEnv.Batches(script))
            {
                using (var cmd = new SqlCommand(batch, conn) { CommandTimeout = 300 }) cmd.ExecuteNonQuery();
            }
        }
        SqlConnection.ClearAllPools();
    }

    public static void Exec(string cs, string sql, int timeout = 60)
    {
        using (var conn = new SqlConnection(cs))
        {
            conn.Open();
            using (var cmd = new SqlCommand(sql, conn) { CommandTimeout = timeout }) cmd.ExecuteNonQuery();
        }
    }

    public void Exec(string sql) => Exec(ConnectionString, sql);

    public object? Scalar(string sql)
    {
        using (var conn = new SqlConnection(ConnectionString))
        {
            conn.Open();
            using (var cmd = new SqlCommand(sql, conn)) return cmd.ExecuteScalar();
        }
    }

    public List<object[]> Rows(string sql)
    {
        var list = new List<object[]>();
        using (var conn = new SqlConnection(ConnectionString))
        {
            conn.Open();
            using (var cmd = new SqlCommand(sql, conn))
            using (var r = cmd.ExecuteReader())
            {
                while (r.Read())
                {
                    var row = new object[r.FieldCount];
                    r.GetValues(row);
                    list.Add(row);
                }
            }
        }
        return list;
    }

    public void Dispose()
    {
        if (!_created) return;
        SqlConnection.ClearAllPools();
        var master = new SqlConnectionStringBuilder(TestEnv.Conn) { InitialCatalog = "master" }.ConnectionString;
        try
        {
            Exec(master, $"IF DB_ID(N'{Name}') IS NOT NULL BEGIN ALTER DATABASE [{Name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Name}]; END", 120);
        }
        catch
        {
            // best effort; the name is unique so a leftover never collides
        }
    }
}

[CollectionDefinition("sql")]
public sealed class SqlCollection : ICollectionFixture<ScratchDatabase>
{
}

/// <summary>A local stand-in for POST /api/sync/products.</summary>
public sealed class FakeRoute : IDisposable
{
    private readonly HttpListener _listener = new HttpListener();
    private readonly CancellationTokenSource _cts = new CancellationTokenSource();
    private readonly Task _loop;

    public FakeRoute()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        BaseUrl = "http://127.0.0.1:" + port;
        _listener.Prefixes.Add(BaseUrl + "/");
        _listener.Start();
        _loop = Task.Run(LoopAsync);
    }

    public string BaseUrl { get; }
    public string ExpectedKey { get; set; } = "it-key";
    /// <summary>When set, the whole request gets this HTTP status.</summary>
    public int? ForceStatus { get; set; }
    public Func<JObject, (string Status, string? Reason)> StatusFor { get; set; } = _ => ("updated", null);
    public List<(string PathAndQuery, string? Auth, JObject Body)> Requests { get; } = new List<(string, string?, JObject)>();

    public IEnumerable<JObject> Items => Requests.SelectMany(r => r.Body["items"]!.Children<JObject>());

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { return; }
            try
            {
                string body;
                using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8)) body = await reader.ReadToEndAsync();
                var auth = ctx.Request.Headers["Authorization"];
                var json = JObject.Parse(body);
                lock (Requests) Requests.Add((ctx.Request.Url!.PathAndQuery, auth, json));

                int status;
                string response;
                if (auth != "Bearer " + ExpectedKey) { status = 401; response = "{\"error\":\"Unauthorized\"}"; }
                else if (ForceStatus.HasValue) { status = ForceStatus.Value; response = "{\"error\":\"forced\"}"; }
                else
                {
                    status = 200;
                    var results = new JArray();
                    foreach (var item in json["items"]!.Children<JObject>())
                    {
                        var (s, reason) = StatusFor(item);
                        var r = new JObject { ["mssqlProductId"] = item["mssqlProductId"], ["status"] = s };
                        if (reason != null) r["reason"] = reason;
                        results.Add(r);
                    }
                    var dry = ctx.Request.QueryString["dryRun"] == "1";
                    response = new JObject { ["dryRun"] = dry, ["summary"] = new JObject(), ["results"] = results }.ToString();
                }
                var bytes = Encoding.UTF8.GetBytes(response);
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
                ctx.Response.Close();
            }
            catch
            {
                try { ctx.Response.Abort(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch { }
        try { _loop.Wait(2000); } catch { }
    }
}

/// <summary>
/// A scratch copy of the billing database exactly as restored from the backup: NO sql/install.sql, no VBH_ objects, no triggers,
/// no Service Broker. Polling mode must work against this, with a SELECT-only login, and change nothing in it.
/// </summary>
public sealed class BillingOnlyDatabase : IDisposable
{
    public string Name { get; } = "VBH_PollIT_" + Guid.NewGuid().ToString("N").Substring(0, 10);
    /// <summary>The SELECT-only login the service would use (created by running sql/create-readonly-login.sql, renamed to be unique).</summary>
    public string ReaderLogin { get; } = "vbh_it_reader_" + Guid.NewGuid().ToString("N").Substring(0, 8);
    public string AdminConnectionString { get; } = "";
    public string ReaderConnectionString { get; } = "";
    private readonly string _master = "";
    private readonly bool _created;

    public BillingOnlyDatabase()
    {
        if (TestEnv.SkipReason() != null) return;
        _master = new SqlConnectionStringBuilder(TestEnv.Conn) { InitialCatalog = "master", ConnectTimeout = 15 }.ConnectionString;
        ScratchDatabase.Exec(_master, $@"RESTORE DATABASE [{Name}] FROM DISK = N'{TestEnv.BackupPath}' WITH FILE = 2,
            MOVE N'Variety_Book_House_DB_New' TO N'/var/opt/mssql/data/{Name}.mdf',
            MOVE N'Variety_Book_House_DB_New_log' TO N'/var/opt/mssql/data/{Name}_log.ldf', RECOVERY", 600);
        _created = true;
        // The backup was taken in a restricted access mode; only sysadmins could open the restored copy. Billing users get in on the real server.
        ScratchDatabase.Exec(_master, $"ALTER DATABASE [{Name}] SET MULTI_USER WITH ROLLBACK IMMEDIATE", 120);
        AdminConnectionString = new SqlConnectionStringBuilder(TestEnv.Conn) { InitialCatalog = Name, ConnectTimeout = 15, ApplicationName = "VbhPollIT-admin" }.ConnectionString;

        // The reader login is created by the real script (only the login name is made unique, the password is random and never printed).
        var password = "Vbh!" + Guid.NewGuid().ToString("N") + "Aa1";
        var script = File.ReadAllText(Path.Combine(TestEnv.RepoRoot()!, "sql", "create-readonly-login.sql"))
            .Replace("$(SyncPassword)", password)
            .Replace("vbh_reader", ReaderLogin);
        using (var conn = new SqlConnection(AdminConnectionString))
        {
            conn.Open();
            foreach (var batch in TestEnv.Batches(script))
                using (var cmd = new SqlCommand(batch, conn) { CommandTimeout = 60 }) cmd.ExecuteNonQuery();
        }
        ReaderConnectionString = new SqlConnectionStringBuilder(TestEnv.Conn)
        {
            InitialCatalog = Name, UserID = ReaderLogin, Password = password, ConnectTimeout = 15, ApplicationName = "VbhPollIT-reader",
        }.ConnectionString;
        SqlConnection.ClearAllPools();
    }

    public void Exec(string sql, int timeout = 120) => ScratchDatabase.Exec(AdminConnectionString, sql, timeout);

    public object? Scalar(string sql)
    {
        using (var conn = new SqlConnection(AdminConnectionString))
        {
            conn.Open();
            using (var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 }) return cmd.ExecuteScalar();
        }
    }

    public List<object[]> Rows(string sql)
    {
        var list = new List<object[]>();
        using (var conn = new SqlConnection(AdminConnectionString))
        {
            conn.Open();
            using (var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 })
            using (var r = cmd.ExecuteReader())
            {
                while (r.Read())
                {
                    var row = new object[r.FieldCount];
                    r.GetValues(row);
                    list.Add(row);
                }
            }
        }
        return list;
    }

    public void Dispose()
    {
        if (!_created) return;
        SqlConnection.ClearAllPools();
        try
        {
            ScratchDatabase.Exec(_master, $"IF DB_ID(N'{Name}') IS NOT NULL BEGIN ALTER DATABASE [{Name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Name}]; END", 120);
            ScratchDatabase.Exec(_master, $"IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'{ReaderLogin}') DROP LOGIN [{ReaderLogin}];", 60);
        }
        catch
        {
            // best effort; names are unique
        }
    }
}

[CollectionDefinition("billing-only")]
public sealed class BillingOnlyCollection : ICollectionFixture<BillingOnlyDatabase>
{
}
