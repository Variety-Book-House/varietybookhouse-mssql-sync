using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Vbh.Sync.Core;
using Vbh.Sync.Data;
using Xunit;
using Xunit.Abstractions;

namespace Vbh.Sync.Integration.Tests;

internal sealed class QuietLog : ISyncLog
{
    public List<string> Lines { get; } = new List<string>();
    public void Info(string message) { lock (Lines) Lines.Add("INFO " + message); }
    public void Warn(string message, Exception? ex = null) { lock (Lines) Lines.Add("WARN " + message); }
    public void Error(string message, Exception? ex = null) { lock (Lines) Lines.Add("ERROR " + message); }
}

/// <summary>Everything a test needs around a scratch billing database: a fake website, a state file, a syncer.</summary>
internal sealed class PollingHarness : IDisposable
{
    private static long _nextId;
    public readonly BillingOnlyDatabase Db;
    public readonly FakeRoute Route = new FakeRoute();
    public readonly QuietLog Log = new QuietLog();
    public readonly string Dir = Path.Combine(Path.GetTempPath(), "vbhpoll-" + Guid.NewGuid().ToString("N").Substring(0, 8));
    public string StateFile => Path.Combine(Dir, "state.bin");

    public PollingHarness(BillingOnlyDatabase db)
    {
        Db = db;
        Route.StatusFor = item => (item["action"]!.ToString() == "created" ? "inserted" : "updated", null);
        if (TestEnv.SkipReason() == null && Interlocked.Read(ref _nextId) == 0)
            Interlocked.CompareExchange(ref _nextId, Convert.ToInt64(Db.Scalar("SELECT MAX(Product_ID) FROM dbo.Product_Info")) + 100000, 0);
    }

    public PollingSyncer Syncer(string? connection = null, int maxPerCycle = 5000, int fullScanMinutes = 60)
    {
        var cs = connection ?? Db.ReaderConnectionString;
        return new PollingSyncer(new SqlPollingSource(cs), new SqlProductReader(cs), new FilePollingStateStore(StateFile),
            new HttpSyncApi(Route.BaseUrl, Route.ExpectedKey, TimeSpan.FromSeconds(20)), Log, SystemClock.Instance,
            new SyncEngineOptions { BatchSize = 100, LogReadLimit = 1000, MaxAttempts = 3 },
            new PollingOptions { MaxPerCycle = maxPerCycle, FullScanInterval = TimeSpan.FromMinutes(fullScanMinutes) });
    }

    /// <summary>Rounds until one reports nothing to do; returns the items the website received meanwhile.</summary>
    public async Task<List<JObject>> SyncUntilQuiet(PollingSyncer s, int maxRounds = 30)
    {
        int before;
        lock (Route.Requests) before = Route.Items.Count();
        for (var i = 0; i < maxRounds; i++)
        {
            var r = await s.RunRoundAsync(false, false, CancellationToken.None);
            Assert.True(r.Outcome == PollOutcome.Synced || r.Outcome == PollOutcome.Unchanged, "round ended as " + r);
            if (r.Outcome == PollOutcome.Unchanged || r.Created + r.Updated == 0) break;
        }
        lock (Route.Requests) return Route.Items.Skip(before).ToList();
    }

    public static long NewId() => Interlocked.Increment(ref _nextId);

    /// <summary>Inserts products with SqlBulkCopy: a bulk load, the kind of write that would not fire a trigger.</summary>
    public long[] BulkInsertProducts(int count, string tag, string qty = "7", decimal mrp = 249.50m)
    {
        var m = Db.Rows(@"SELECT (SELECT TOP 1 Publication_Id FROM dbo.Publication_Master WHERE LTRIM(RTRIM(Publication)) NOT IN ('', 'NA', 'N/A') ORDER BY Publication_Id),
                                 (SELECT TOP 1 Subjaect_Id FROM dbo.Subjaect_Master WHERE LTRIM(RTRIM(Subjaect)) NOT IN ('', 'NA', 'N/A') ORDER BY Subjaect_Id),
                                 (SELECT TOP 1 Author_Id FROM dbo.Author_Master WHERE LTRIM(RTRIM(Author)) NOT IN ('', 'NA', 'N/A') ORDER BY Author_Id)")[0];
        var products = new DataTable();
        foreach (var c in new[] { "Product_ID", "Publication_Id", "Subjaect_Id", "Author_Id" }) products.Columns.Add(c, typeof(long));
        products.Columns.Add("Product_Title", typeof(string));
        products.Columns.Add("Product_Barcode", typeof(string));
        products.Columns.Add("Pro_MRP", typeof(decimal));
        var stock = new DataTable();
        foreach (var c in new[] { "Admin_Stock_ID", "Product_ID", "Center_ID" }) stock.Columns.Add(c, typeof(long));
        stock.Columns.Add("Qty", typeof(string));
        var ids = new long[count];
        for (var i = 0; i < count; i++)
        {
            var id = NewId();
            ids[i] = id;
            products.Rows.Add(id, (long)m[0], (long)m[1], (long)m[2], "  BULK " + tag + " " + id + " ", "PIT" + id, mrp);
            stock.Rows.Add(id, id, 2L, qty);
        }
        using (var conn = new SqlConnection(Db.AdminConnectionString))
        {
            conn.Open();
            Bulk(conn, "dbo.Product_Info", products);
            Bulk(conn, "dbo.Admin_Stock", stock);
        }
        return ids;
    }

    private static void Bulk(SqlConnection conn, string table, DataTable data)
    {
        using (var bulk = new SqlBulkCopy(conn) { DestinationTableName = table, BulkCopyTimeout = 120 })   // default options: triggers are NOT fired
        {
            foreach (DataColumn c in data.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
            bulk.WriteToServer(data);
        }
    }

    public void Dispose()
    {
        Route.Dispose();
        try { Directory.Delete(Dir, true); } catch { }
    }
}

/// <summary>A picture of everything in a database that "a change in the billing database" could mean.</summary>
internal static class CatalogSnapshot
{
    public static SortedDictionary<string, string> Take(string connectionString)
    {
        var d = new SortedDictionary<string, string>(StringComparer.Ordinal);
        using (var conn = new SqlConnection(connectionString))
        {
            conn.Open();
            d["sys.objects"] = Lines(conn, "SELECT o.object_id, o.name, o.type, CONVERT(varchar(30), o.create_date, 121), CONVERT(varchar(30), o.modify_date, 121), o.parent_object_id, o.schema_id FROM sys.objects o ORDER BY o.object_id");
            d["sys.triggers"] = Lines(conn, "SELECT t.object_id, t.name, t.parent_id, t.is_disabled, CONVERT(varchar(30), t.modify_date, 121) FROM sys.triggers t ORDER BY t.object_id");
            d["sys.sql_modules"] = Lines(conn, "SELECT m.object_id, CHECKSUM(m.definition) FROM sys.sql_modules m ORDER BY m.object_id");
            d["sys.columns"] = Lines(conn, "SELECT c.object_id, c.column_id, c.name, c.system_type_id, c.max_length FROM sys.columns c JOIN sys.objects o ON o.object_id = c.object_id WHERE o.is_ms_shipped = 0 ORDER BY c.object_id, c.column_id");
            d["sys.indexes"] = Lines(conn, "SELECT i.object_id, i.index_id, i.name, i.type FROM sys.indexes i JOIN sys.objects o ON o.object_id = i.object_id WHERE o.is_ms_shipped = 0 ORDER BY i.object_id, i.index_id");
            d["sys.database"] = Lines(conn, "SELECT is_broker_enabled, service_broker_guid, compatibility_level, state, is_read_only, is_trustworthy_on, is_read_committed_snapshot_on, snapshot_isolation_state, is_auto_create_stats_on, is_auto_update_stats_on, recovery_model FROM sys.databases WHERE database_id = DB_ID()");
            d["service broker"] = Lines(conn, "SELECT (SELECT COUNT(*) FROM sys.service_queues WHERE is_ms_shipped = 0), (SELECT COUNT(*) FROM sys.services WHERE principal_id IS NOT NULL OR service_id > 10), (SELECT COUNT(*) FROM sys.service_contracts WHERE service_contract_id > 5), (SELECT COUNT(*) FROM sys.service_message_types WHERE message_type_id > 16), (SELECT COUNT(*) FROM sys.conversation_endpoints)");
            d["principals"] = Lines(conn, "SELECT principal_id, name, type, CONVERT(varchar(30), modify_date, 121) FROM sys.database_principals ORDER BY principal_id");
            d["permissions"] = Lines(conn, "SELECT class, major_id, minor_id, grantee_principal_id, permission_name, state FROM sys.database_permissions ORDER BY class, major_id, minor_id, grantee_principal_id, permission_name");
            d["role members"] = Lines(conn, "SELECT role_principal_id, member_principal_id FROM sys.database_role_members ORDER BY 1, 2");
            d["schemas"] = Lines(conn, "SELECT schema_id, name FROM sys.schemas ORDER BY schema_id");
            d["stats (names)"] = Lines(conn, "SELECT s.object_id, s.stats_id, s.name, s.auto_created, s.user_created FROM sys.stats s JOIN sys.objects o ON o.object_id = s.object_id WHERE o.is_ms_shipped = 0 ORDER BY s.object_id, s.stats_id");

            // every user table: exact row count and a checksum over all its rows
            var tables = new List<string>();
            using (var cmd = new SqlCommand("SELECT QUOTENAME(s.name) + '.' + QUOTENAME(t.name) FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE t.is_ms_shipped = 0 ORDER BY 1", conn))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) tables.Add(r.GetString(0));
            var sb = new System.Text.StringBuilder();
            foreach (var t in tables)
            {
                string row;
                try { row = One(conn, "SELECT CAST(COUNT_BIG(*) AS varchar(20)) + '/' + CAST(ISNULL(CHECKSUM_AGG(BINARY_CHECKSUM(*)), 0) AS varchar(20)) FROM " + t); }
                catch (SqlException) { row = One(conn, "SELECT CAST(COUNT_BIG(*) AS varchar(20)) + '/count-only' FROM " + t); }   // tables with columns BINARY_CHECKSUM cannot take
                sb.Append(t).Append('=').Append(row).Append('\n');
            }
            d["user tables (rows/checksum)"] = sb.ToString();
            d["_tableCount"] = tables.Count.ToString();
        }
        return d;
    }

    private static string One(SqlConnection conn, string sql)
    {
        using (var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 }) return Convert.ToString(cmd.ExecuteScalar()) ?? "";
    }

    private static string Lines(SqlConnection conn, string sql)
    {
        var sb = new System.Text.StringBuilder();
        using (var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 })
        using (var r = cmd.ExecuteReader())
        {
            var vals = new object[r.FieldCount];
            while (r.Read())
            {
                r.GetValues(vals);
                sb.Append(string.Join("|", vals.Select(v => v is DBNull ? "NULL" : v is byte[] b ? BitConverter.ToString(b) : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)))).Append('\n');
            }
        }
        return sb.ToString();
    }

    /// <summary>Names of the sections that differ (never the values: they can contain row data).</summary>
    public static List<string> Diff(SortedDictionary<string, string> a, SortedDictionary<string, string> b) =>
        a.Keys.Union(b.Keys).Where(k => !a.TryGetValue(k, out var x) || !b.TryGetValue(k, out var y) || x != y).ToList();
}

[Collection("billing-only")]
public sealed class PollingEndToEndTests : IDisposable
{
    private readonly BillingOnlyDatabase _db;
    private readonly PollingHarness _h;
    private readonly ITestOutputHelper _out;

    public PollingEndToEndTests(BillingOnlyDatabase db, ITestOutputHelper output)
    {
        _db = db;
        _out = output;
        _h = new PollingHarness(db);
    }

    public void Dispose() => _h.Dispose();

    private int TrackedCount() => Convert.ToInt32(_db.Scalar("SELECT COUNT(*) FROM (SELECT Product_ID FROM dbo.Product_Info WHERE Product_ID IS NOT NULL AND LTRIM(RTRIM(ISNULL(Product_Barcode, ''))) NOT IN ('', '0') GROUP BY Product_ID) x"));

    [SqlFact]
    public async Task The_database_has_nothing_of_ours_and_the_reader_login_is_select_only()
    {
        Assert.Equal(0, Convert.ToInt32(_db.Scalar("SELECT COUNT(*) FROM sys.objects WHERE name LIKE 'VBH[_]%' OR name LIKE 'trg[_]VBH%'")));
        Assert.Equal(0, Convert.ToInt32(_db.Scalar("SELECT COUNT(*) FROM sys.triggers")));
        Assert.Equal(0, Convert.ToInt32(_db.Scalar("SELECT CAST(is_broker_enabled AS int) FROM sys.databases WHERE database_id = DB_ID()")));

        // exactly five object grants, all SELECT, for the reader
        var grants = _db.Rows($"SELECT OBJECT_NAME(p.major_id), p.permission_name FROM sys.database_permissions p JOIN sys.database_principals u ON u.principal_id = p.grantee_principal_id WHERE u.name = N'{_db.ReaderLogin}' AND p.class = 1 ORDER BY 1");
        Assert.Equal(new[] { "Admin_Stock", "Author_Master", "Product_Info", "Publication_Master", "Subjaect_Master" }, grants.Select(g => (string)g[0]).ToArray());
        Assert.All(grants, g => Assert.Equal("SELECT", (string)g[1]));

        using (var conn = new SqlConnection(_db.ReaderConnectionString))
        {
            conn.Open();
            Assert.True(Convert.ToInt64(new SqlCommand("SELECT COUNT(*) FROM dbo.Product_Info", conn).ExecuteScalar()) > 100000);
            foreach (var write in new[]
            {
                "UPDATE dbo.Product_Info SET Pro_MRP = Pro_MRP WHERE Product_ID = -1",
                "DELETE FROM dbo.Admin_Stock WHERE Product_ID = -1",
                "INSERT INTO dbo.Publication_Master (Publication_Id, Publication) VALUES (-1, 'x')",
                "CREATE TABLE dbo.VBH_Should_Not_Exist (a int)",
                "TRUNCATE TABLE dbo.Author_Master",
            })
            {
                var ex = Assert.ThrowsAny<SqlException>(() => new SqlCommand(write, conn).ExecuteNonQuery());
                Assert.Contains(ex.Number, new[] { 229, 262, 1088 });   // permission denied
            }
        }
    }

    [SqlFact]
    public async Task Readonly_login_can_baseline_detect_insert_and_send()
    {
        var s = _h.Syncer();   // the SELECT-only login
        var sw = Stopwatch.StartNew();
        var baseline = await s.BaselineAsync(false, false, CancellationToken.None);
        _out.WriteLine("baseline of " + baseline.Tracked + " products: " + sw.ElapsedMilliseconds + " ms; state file " + new FileInfo(_h.StateFile).Length + " bytes");
        Assert.Equal(PollOutcome.Done, baseline.Outcome);
        Assert.Equal(TrackedCount(), baseline.Tracked);
        Assert.Empty(_h.Route.Requests);                     // the baseline sent nothing

        // a restart loads the file again
        sw.Restart();
        var s2 = _h.Syncer();
        Assert.Equal(baseline.Tracked, s2.State.Settled.Count);
        _out.WriteLine("state load: " + sw.ElapsedMilliseconds + " ms");

        Assert.Equal(PollOutcome.Unchanged, (await s2.RunRoundAsync(false, false, CancellationToken.None)).Outcome);

        var ids = _h.BulkInsertProducts(1, "reader");
        var items = await _h.SyncUntilQuiet(s2);

        var item = Assert.Single(items);
        Assert.Equal(ids[0], (long)item["mssqlProductId"]!);
        Assert.Equal("created", (string)item["action"]!);
        Assert.Equal("PIT" + ids[0], (string)item["barcode"]!);
        Assert.Equal("BULK reader " + ids[0], (string)item["title"]!);
        Assert.Equal(249.50m, (decimal)item["mrp"]!);
        Assert.Equal(7, (int)item["stock"]!);
        Assert.NotNull(item["publisher"]);
        Assert.Equal(baseline.Tracked + 1, _h.Syncer().State.Settled.Count);
        _db.Exec("DELETE FROM dbo.Admin_Stock WHERE Product_ID = " + ids[0] + "; DELETE FROM dbo.Product_Info WHERE Product_ID = " + ids[0]);
    }

    [SqlFact]
    public async Task Detects_every_kind_of_change_even_without_triggers()
    {
        var s = _h.Syncer();
        Assert.Equal(PollOutcome.Done, (await s.BaselineAsync(false, false, CancellationToken.None)).Outcome);
        var tracked = s.State.Settled.Count;

        var ids = _h.BulkInsertProducts(4, "detect");
        var items = await _h.SyncUntilQuiet(s);
        Assert.Equal(ids.OrderBy(i => i), items.Select(i => (long)i["mssqlProductId"]!).OrderBy(i => i));
        Assert.All(items, i => Assert.Equal("created", (string)i["action"]!));
        Assert.Equal(tracked + 4, s.State.Settled.Count);

        // 1. price change
        _db.Exec("UPDATE dbo.Product_Info SET Pro_MRP = 999.00 WHERE Product_ID = " + ids[0]);
        items = await _h.SyncUntilQuiet(s);
        var item = Assert.Single(items);
        Assert.Equal(ids[0], (long)item["mssqlProductId"]!);
        Assert.Equal("updated", (string)item["action"]!);

        // 2. stock change
        _db.Exec("UPDATE dbo.Admin_Stock SET Qty = '42' WHERE Product_ID = " + ids[1]);
        items = await _h.SyncUntilQuiet(s);
        item = Assert.Single(items);
        Assert.Equal(ids[1], (long)item["mssqlProductId"]!);
        Assert.Equal(42, (int)item["stock"]!);

        // 3. title change
        _db.Exec("UPDATE dbo.Product_Info SET Product_Title = 'RENAMED BOOK' WHERE Product_ID = " + ids[2]);
        items = await _h.SyncUntilQuiet(s);
        Assert.Equal(ids[2], (long)Assert.Single(items)["mssqlProductId"]!);

        // 4. barcode change
        _db.Exec("UPDATE dbo.Product_Info SET Product_Barcode = 'PITNEW" + ids[3] + "' WHERE Product_ID = " + ids[3]);
        items = await _h.SyncUntilQuiet(s);
        item = Assert.Single(items);
        Assert.Equal("PITNEW" + ids[3], (string)item["barcode"]!);

        // 5. a change that only touches a trailing space is not a change
        _db.Exec("UPDATE dbo.Product_Info SET Product_Title = 'RENAMED BOOK   ' WHERE Product_ID = " + ids[2]);
        Assert.Empty(await _h.SyncUntilQuiet(s));

        // 6. delete: nothing is sent, the product leaves the state
        _db.Exec("DELETE FROM dbo.Admin_Stock WHERE Product_ID = " + ids[0] + "; DELETE FROM dbo.Product_Info WHERE Product_ID = " + ids[0]);
        Assert.Empty(await _h.SyncUntilQuiet(s));
        Assert.False(s.State.Settled.ContainsKey(ids[0]));
        Assert.Equal(tracked + 3, s.State.Settled.Count);

        // 7. a barcode that becomes "0" leaves the tracked set (never sent)
        _db.Exec("UPDATE dbo.Product_Info SET Product_Barcode = '0' WHERE Product_ID = " + ids[1]);
        Assert.Empty(await _h.SyncUntilQuiet(s));
        Assert.False(s.State.Settled.ContainsKey(ids[1]));

        // 8. a renamed publisher changes every product that uses it (a master table edit: triggers mode would not see it)
        var pub = _db.Rows("SELECT TOP 1 pm.Publication_Id, pm.Publication, COUNT(*) FROM dbo.Publication_Master pm JOIN dbo.Product_Info p ON p.Publication_Id = pm.Publication_Id WHERE LTRIM(RTRIM(ISNULL(p.Product_Barcode, ''))) NOT IN ('', '0') GROUP BY pm.Publication_Id, pm.Publication HAVING COUNT(*) BETWEEN 3 AND 20 ORDER BY pm.Publication_Id")[0];
        var expected = _db.Rows("SELECT Product_ID FROM dbo.Product_Info WHERE Publication_Id = " + (long)pub[0] + " AND LTRIM(RTRIM(ISNULL(Product_Barcode, ''))) NOT IN ('', '0')").Select(r => (long)r[0]).OrderBy(x => x).ToList();
        _db.Exec("UPDATE dbo.Publication_Master SET Publication = Publication + ' RENAMED' WHERE Publication_Id = " + (long)pub[0]);
        items = await _h.SyncUntilQuiet(s);
        Assert.Equal(expected, items.Select(i => (long)i["mssqlProductId"]!).Distinct().OrderBy(x => x).ToList());
        _db.Exec("UPDATE dbo.Publication_Master SET Publication = REPLACE(Publication, ' RENAMED', '') WHERE Publication_Id = " + (long)pub[0]);
        items = await _h.SyncUntilQuiet(s);
        Assert.Equal(expected.Count, items.Select(i => (long)i["mssqlProductId"]!).Distinct().Count());   // and back again

        _db.Exec("DELETE FROM dbo.Admin_Stock WHERE Product_ID IN (" + string.Join(",", ids) + "); DELETE FROM dbo.Product_Info WHERE Product_ID IN (" + string.Join(",", ids) + ")");
    }

    [SqlFact]
    public async Task Truncated_stock_table_is_detected_and_the_cap_spreads_it_over_rounds()
    {
        var s = _h.Syncer(maxPerCycle: 300);
        Assert.Equal(PollOutcome.Done, (await s.BaselineAsync(false, false, CancellationToken.None)).Outcome);
        var expected = Convert.ToInt32(_db.Scalar(@"SELECT COUNT(*) FROM (SELECT p.Product_ID FROM dbo.Product_Info p
            WHERE LTRIM(RTRIM(ISNULL(p.Product_Barcode, ''))) NOT IN ('', '0')
              AND EXISTS (SELECT 1 FROM dbo.Admin_Stock s WHERE s.Product_ID = p.Product_ID AND LTRIM(RTRIM(ISNULL(s.Qty, ''))) <> '') GROUP BY p.Product_ID) x"));
        Assert.True(expected > 1000, "test data should have many products with stock, found " + expected);

        _db.Exec("SELECT * INTO dbo.zz_stock_copy FROM dbo.Admin_Stock; TRUNCATE TABLE dbo.Admin_Stock;");
        try
        {
            var dry = await s.RunRoundAsync(true, true, CancellationToken.None);
            Assert.Equal(PollOutcome.DryRun, dry.Outcome);
            Assert.Equal(expected, dry.Updated);
            Assert.Equal(0, dry.Created);
            Assert.Empty(_h.Route.Requests);                // dry run: nothing sent

            var r1 = await s.RunRoundAsync(false, false, CancellationToken.None);
            Assert.Equal(300, r1.ItemsSent);
            Assert.Equal(expected - 300, r1.Deferred);
            Assert.Equal(300, _h.Route.Items.Count());
        }
        finally
        {
            _db.Exec("INSERT INTO dbo.Admin_Stock SELECT * FROM dbo.zz_stock_copy; DROP TABLE dbo.zz_stock_copy;");
        }
    }

    [SqlFact]
    public async Task Catchup_sends_a_slice_as_created_and_resumes_after_a_restart()
    {
        var total = TrackedCount();
        var s = _h.Syncer();
        var dry = await s.CatchupAsync(true, false, 250, CancellationToken.None);
        Assert.Equal(PollOutcome.DryRun, dry.Outcome);
        Assert.Equal(total, dry.Created);
        Assert.False(File.Exists(_h.StateFile));
        Assert.Empty(_h.Route.Requests);

        var first = await s.CatchupAsync(false, false, 250, CancellationToken.None);
        Assert.Equal(PollOutcome.Partial, first.Outcome);
        Assert.Equal(250, first.ItemsSent);
        Assert.All(_h.Route.Items, i => Assert.Equal("created", (string)i["action"]!));
        Assert.All(_h.Route.Items, i => Assert.NotNull(i["title"]));
        Assert.Equal(PollOutcome.NoBaseline, (await _h.Syncer().RunRoundAsync(false, false, CancellationToken.None)).Outcome);

        var resumed = _h.Syncer();    // "restart"
        var second = await resumed.CatchupAsync(true, false, null, CancellationToken.None);
        Assert.Equal(total - 250, second.Created);
        Assert.Equal(250, second.Unchanged);
    }

    [SqlFact]
    public async Task The_probe_is_stable_and_moves_with_every_kind_of_edit()
    {
        var src = new SqlPollingSource(_db.ReaderConnectionString);
        var p0 = await src.ReadProbeAsync(CancellationToken.None);
        Assert.Equal(p0, await src.ReadProbeAsync(CancellationToken.None));
        var ids = _h.BulkInsertProducts(1, "probe");
        var pInsert = await src.ReadProbeAsync(CancellationToken.None);
        Assert.NotEqual(p0, pInsert);

        foreach (var edit in new[]
        {
            "UPDATE dbo.Product_Info SET Pro_MRP = Pro_MRP + 1 WHERE Product_ID = " + ids[0],
            "UPDATE dbo.Admin_Stock SET Qty = '91' WHERE Product_ID = " + ids[0],
            "UPDATE dbo.Product_Info SET Product_Title = 'changed title' WHERE Product_ID = " + ids[0],
            "UPDATE dbo.Publication_Master SET Publication = Publication + 'x' WHERE Publication_Id = (SELECT TOP 1 Publication_Id FROM dbo.Product_Info WHERE Product_ID = " + ids[0] + ")",
        })
        {
            var before = await src.ReadProbeAsync(CancellationToken.None);
            _db.Exec(edit);
            Assert.NotEqual(before, await src.ReadProbeAsync(CancellationToken.None));
        }
        _db.Exec("UPDATE dbo.Publication_Master SET Publication = LEFT(Publication, LEN(Publication) - 1) WHERE Publication_Id = (SELECT TOP 1 Publication_Id FROM dbo.Product_Info WHERE Product_ID = " + ids[0] + ")");
        _db.Exec("DELETE FROM dbo.Admin_Stock WHERE Product_ID = " + ids[0] + "; DELETE FROM dbo.Product_Info WHERE Product_ID = " + ids[0]);
        Assert.Equal(p0, await src.ReadProbeAsync(CancellationToken.None));   // back to the original rows, the original number
        _out.WriteLine("probe: " + Time(() => src.ReadProbeAsync(CancellationToken.None).GetAwaiter().GetResult()) + " ms; full pass: " + Time(() => src.ReadHashesAsync(CancellationToken.None).GetAwaiter().GetResult()) + " ms");
    }

    private static long Time(Action a)
    {
        var sw = Stopwatch.StartNew();
        a();
        return sw.ElapsedMilliseconds;
    }

    /// <summary>THE KEY TEST. A whole polling session, with a login that can only SELECT, changes nothing in the billing database.</summary>
    [SqlFact]
    public async Task A_full_polling_session_changes_nothing_in_the_billing_database()
    {
        var s = _h.Syncer();                       // runs as the SELECT-only login
        var s0 = CatalogSnapshot.Take(_db.AdminConnectionString);
        Assert.True(int.Parse(s0["_tableCount"]) > 100, "the snapshot should cover the whole billing schema");

        // --- the session, part 1: baseline and idle rounds
        Assert.Equal(PollOutcome.Done, (await s.BaselineAsync(false, false, CancellationToken.None)).Outcome);
        Assert.Equal(PollOutcome.Unchanged, (await s.RunRoundAsync(false, false, CancellationToken.None)).Outcome);
        Assert.Equal(PollOutcome.Synced, (await s.RunRoundAsync(true, false, CancellationToken.None)).Outcome);
        var s1 = CatalogSnapshot.Take(_db.AdminConnectionString);
        var d01 = CatalogSnapshot.Diff(s0, s1);
        _out.WriteLine("sections that changed during baseline and idle rounds: " + (d01.Count == 0 ? "none" : string.Join(", ", d01)));
        var changed01 = d01.Where(k => k != "stats (names)").ToList();
        Assert.True(changed01.Count == 0, "baseline and idle rounds changed: " + string.Join(", ", changed01));

        // --- billing keeps working: edits, a bulk load, a delete, a master rename (these DO change billing data, on purpose)
        var ids = _h.BulkInsertProducts(3, "key");
        _db.Exec("UPDATE dbo.Product_Info SET Pro_MRP = 555 WHERE Product_ID = " + ids[0]);
        _db.Exec("UPDATE dbo.Admin_Stock SET Qty = '11' WHERE Product_ID = " + ids[1]);
        _db.Exec("DELETE FROM dbo.Admin_Stock WHERE Product_ID = " + ids[2] + "; DELETE FROM dbo.Product_Info WHERE Product_ID = " + ids[2]);
        var s2 = CatalogSnapshot.Take(_db.AdminConnectionString);
        Assert.Contains("user tables (rows/checksum)", CatalogSnapshot.Diff(s1, s2));   // the snapshot does notice data changes

        // --- the session, part 2: detect and send, idle, dry runs, a partial catchup with --force
        var items = await _h.SyncUntilQuiet(s);
        Assert.Equal(2, items.Select(i => (long)i["mssqlProductId"]!).Distinct().Count());   // ids[0] created+changed once, ids[1] once; the deleted one never
        Assert.Equal(PollOutcome.Unchanged, (await s.RunRoundAsync(false, false, CancellationToken.None)).Outcome);
        Assert.Equal(PollOutcome.DryRun, (await s.RunRoundAsync(false, true, CancellationToken.None)).Outcome);
        Assert.Equal(PollOutcome.DryRun, (await s.CatchupAsync(true, true, null, CancellationToken.None)).Outcome);
        Assert.Equal(PollOutcome.Partial, (await s.CatchupAsync(false, true, 200, CancellationToken.None)).Outcome);
        var src = new SqlPollingSource(_db.ReaderConnectionString);
        var info = await src.ReadInfoAsync(CancellationToken.None);
        Assert.Equal(0, info.WritePermissions);
        await src.ReadProbeAsync(CancellationToken.None);
        await src.ReadHashesAsync(CancellationToken.None);

        var s3 = CatalogSnapshot.Take(_db.AdminConnectionString);

        // --- assert: NOTHING changed during the whole session (s2 was taken after the billing edits, before polling read them)
        var diff = CatalogSnapshot.Diff(s2, s3);
        _out.WriteLine("sections that changed during the polling session: " + (diff.Count == 0 ? "none" : string.Join(", ", diff)));
        var changed = diff.Where(k => k != "stats (names)").ToList();
        Assert.True(changed.Count == 0, "the polling session changed: " + string.Join(", ", changed));
        Assert.Equal(s2["sys.objects"], s3["sys.objects"]);
        Assert.Equal(s2["sys.triggers"], s3["sys.triggers"]);
        Assert.Equal(s2["sys.database"], s3["sys.database"]);
        Assert.Equal(s2["user tables (rows/checksum)"], s3["user tables (rows/checksum)"]);
        Assert.Equal("", s3["sys.triggers"]);
        Assert.StartsWith("False|", s3["sys.database"]);   // Service Broker is still off

        // optimiser statistics: SQL Server may auto-create column statistics for ANY read query. They are internal
        // and invisible to billing, but they are metadata; report them rather than pretend.
        var statsBefore = s0["stats (names)"].Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var statsAfter = s3["stats (names)"].Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var created = statsAfter.Except(statsBefore).ToList();
        var userCreated = created.Where(l => l.EndsWith("|False|True") || l.Split('|')[4] == "True").ToList();
        _out.WriteLine("optimiser statistics auto-created by SELECTs in this session: " + created.Count + " (user-created: " + userCreated.Count + ")");
        Assert.Empty(userCreated);
        Assert.All(created, l => Assert.Contains("_WA_Sys_", l));

        // negative control: the snapshot really would notice the things the requirement forbids
        _db.Exec("CREATE TABLE dbo.VBH_Change_Log (a int)");
        _db.Exec("CREATE TRIGGER dbo.trg_VBH_control ON dbo.Publication_Master AFTER UPDATE AS SELECT 1 WHERE 1 = 0");
        var control = CatalogSnapshot.Diff(s3, CatalogSnapshot.Take(_db.AdminConnectionString));
        Assert.Contains("sys.objects", control);
        Assert.Contains("sys.triggers", control);
        Assert.Contains("user tables (rows/checksum)", control);
        _db.Exec("DROP TRIGGER dbo.trg_VBH_control; DROP TABLE dbo.VBH_Change_Log;");

        // cleanup of our own test rows (billing data in the scratch copy)
        _db.Exec("DELETE FROM dbo.Admin_Stock WHERE Product_ID IN (" + string.Join(",", ids) + "); DELETE FROM dbo.Product_Info WHERE Product_ID IN (" + string.Join(",", ids) + ")");
    }
}

/// <summary>The hash text the service sends must produce exactly the rows of the view in sql/install.sql.</summary>
[Collection("sql")]
public sealed class PollingHashMatchesViewTests
{
    private readonly ScratchDatabase _db;

    public PollingHashMatchesViewTests(ScratchDatabase db) => _db = db;

    private static string Norm(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim().TrimEnd(';').Trim();

    private async Task AssertSameRows()
    {
        var view = new Dictionary<long, string>();
        foreach (var r in _db.Rows("SELECT Product_ID, Hash FROM dbo.VBH_Product_Hash")) view[(long)r[0]] = BitConverter.ToString((byte[])r[1]);

        var polled = await new SqlPollingSource(_db.ConnectionString).ReadHashesAsync(CancellationToken.None);

        Assert.True(view.Count > 100000);
        Assert.Equal(view.Count, polled.Count);
        foreach (var kv in view) Assert.Equal(kv.Value, BitConverter.ToString(polled[kv.Key].ToBytes()));
    }

    [SqlFact]
    public async Task Same_rows_as_the_view_on_the_restored_catalogue()
    {
        await AssertSameRows();
    }

    [SqlFact]
    public async Task Same_rows_as_the_view_with_awkward_data()
    {
        var id = Convert.ToInt64(_db.Scalar("SELECT MAX(Product_ID) FROM dbo.Product_Info")) + 500000;
        try
        {
            _db.Exec($@"
INSERT INTO dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES ({id},     '  padded  ', '  PADDED{id}  ', 12.50);
INSERT INTO dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES ({id + 1}, NULL, 'NULLS{id}', NULL);
INSERT INTO dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES ({id + 2}, 'zero barcode', '0', 1);
INSERT INTO dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES ({id + 3}, 'blank barcode', '   ', 1);
INSERT INTO dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES ({id + 4}, 'null barcode', NULL, 1);
INSERT INTO dbo.Product_Info (Product_ID, Product_Title, Product_Barcode, Pro_MRP) VALUES ({id + 5}, 'two stock rows', 'TWO{id}', 3);
INSERT INTO dbo.Admin_Stock (Admin_Stock_ID, Product_ID, Qty, Center_ID) VALUES ({id + 5}, {id + 5}, '4', 2);
INSERT INTO dbo.Admin_Stock (Admin_Stock_ID, Product_ID, Qty, Center_ID) VALUES ({id + 6}, {id + 5}, '9', 2);
INSERT INTO dbo.Admin_Stock (Admin_Stock_ID, Product_ID, Qty, Center_ID) VALUES ({id}, {id}, NULL, 2);");
            await AssertSameRows();
            var polled = await new SqlPollingSource(_db.ConnectionString).ReadHashesAsync(CancellationToken.None);
            Assert.True(polled.ContainsKey(id));
            Assert.True(polled.ContainsKey(id + 5));
            Assert.False(polled.ContainsKey(id + 2));   // "0" barcode is not tracked
            Assert.False(polled.ContainsKey(id + 3));
            Assert.False(polled.ContainsKey(id + 4));
        }
        finally
        {
            _db.Exec($"DELETE FROM dbo.Admin_Stock WHERE Product_ID BETWEEN {id} AND {id + 6}; DELETE FROM dbo.Product_Info WHERE Product_ID BETWEEN {id} AND {id + 6};");
        }
    }

    [SqlFact]
    public void The_view_body_in_the_database_is_the_select_the_service_sends()
    {
        var definition = (string)_db.Scalar("SELECT OBJECT_DEFINITION(OBJECT_ID(N'dbo.VBH_Product_Hash'))")!;
        var m = System.Text.RegularExpressions.Regex.Match(definition, @"\bAS\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var body = definition.Substring(m.Index + m.Length);
        Assert.Equal(Norm(body), Norm(PollingSql.FullHashSelect));
    }
}
